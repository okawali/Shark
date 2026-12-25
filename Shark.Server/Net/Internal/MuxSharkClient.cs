using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shark.Constants;
using Shark.Data;
using Shark.DependencyInjection.Extensions;
using Shark.Net;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Security.Handshake;
using Shark.Utils;
using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    /// <summary>
    /// Transport-agnostic server client for any <see cref="ITransport"/> supporting native per-flow
    /// bidirectional stream multiplexing (for example, the <c>Shark.Quic</c> plugin).
    /// Runs the Shark v9 mutual/0-RTT handshake (channel-bound to <see cref="ITransportConnection.ChannelBinding"/>)
    /// on Control Stream 0, then concurrently serves each accepted proxy stream via <see cref="MuxStreamProtocol"/>
    /// with zero cross-flow head-of-line blocking and zero <c>System.Net.Quic</c> coupling.
    /// </summary>
    internal sealed class MuxSharkClient : SharkClient
    {
        private const int TcpPumpBufferSize = SharkDefaults.MaxDataFramePayloadLength;

        private readonly IKeyMaterialDeriver _keyMaterialDeriver;
        private readonly Lock _syncRoot = new();
        private readonly string _transportName;

        private ITransportConnection? _connection;
        private ITransportStream? _controlStream;
        private int _nextUdpStreamId;
        private int _transportClosed;

        public override event Action<ISocketClient>? RemoteDisconnected;
        public override string TransportName => _transportName;
        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }
        protected override IAuthenticator Authenticator { get; }
        protected override bool UseBlockFraming => false;

        public MuxSharkClient(
            ITransportConnection connection,
            string transportName,
            SharkServer server,
            BindingOptions bindingOptions,
            IServiceProvider serviceProvider,
            ILogger<MuxSharkClient> logger,
            CancellationToken lifetimeToken)
            : base(server, bindingOptions, lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);

            _connection = connection;
            _transportName = string.IsNullOrWhiteSpace(transportName) ? SharkDefaults.DefaultTransportName : transportName;
            Logger = logger;
            ServiceProvider = serviceProvider;
            Authenticator = serviceProvider.GetByConfiguration<IAuthenticator>();
            _keyMaterialDeriver = serviceProvider.GetByConfiguration<IKeyMaterialDeriver>();
        }

        public override async Task AuthAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);

            var connection = _connection ?? throw new ObjectDisposedException(nameof(MuxSharkClient));

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
            handshakeCts.CancelAfter(HandshakeTimeout);

            try
            {
                // Control Stream 0 MUST authenticate before ANY proxy data stream is accepted.
                ITransportStream controlStream = await connection.AcceptStreamAsync(handshakeCts.Token)
                    .ConfigureAwait(false);
                lock (_syncRoot)
                {
                    if (Disposed)
                    {
                        controlStream.Abort();
                        throw new ObjectDisposedException(nameof(MuxSharkClient));
                    }
                    _controlStream = controlStream;
                }

                string expectedCipherName;
                int cipherKeySize;
                int cipherNonceSize;
                using (var templateCipher = ServiceProvider.GetByConfiguration<ISymmetricCipher>())
                {
                    expectedCipherName = templateCipher.Name;
                    cipherKeySize = templateCipher.KeySize;
                    cipherNonceSize = templateCipher.NonceSize;
                }

                var ticketManager = ServiceProvider.GetService<ServerZeroRttTicketManager>();
                var replayGuard = ServiceProvider.GetService<ZeroRttReplayGuard>();

                // When 0-RTT succeeds, ExecuteServerAsync sends SERVER_HELLO (ZeroRttAccepted=true)
                // and returns immediately so RunAcceptStreamLoopAsync serves Data Stream 4 in 0 RTT!
                using var handshakeResult = await SharkHandshake.ExecuteServerAsync(
                    controlStream.AsStream(),
                    fallbackSessionId: Id,
                    authenticator: Authenticator,
                    keyMaterialDeriver: _keyMaterialDeriver,
                    expectedCipherName: expectedCipherName,
                    cipherKeySize: cipherKeySize,
                    cipherNonceSize: cipherNonceSize,
                    channelBinding: connection.ChannelBinding,
                    cipherFactory: () => ServiceProvider.GetByName<ISymmetricCipher>(expectedCipherName),
                    ticketManager: ticketManager,
                    replayGuard: replayGuard,
                    selectSessionId: SelectNegotiatedSessionId,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                if (handshakeResult.SessionId != Id)
                {
                    try
                    {
                        ChangeId(handshakeResult.SessionId);
                    }
                    catch (SharkException ex)
                    {
                        throw new AuthenticationException(
                            $"Failed to assign negotiated session identifier {handshakeResult.SessionId}.",
                            ex);
                    }
                }

                MarkAuthenticated();
                TrackOperation(MonitorControlStreamAsync(controlStream));

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "Authenticated native-mux shark client {Id} (transport={Transport}, cipher={Cipher}, auth={Auth}, zeroRtt={ZeroRtt})",
                        Id,
                        TransportName,
                        handshakeResult.CipherName,
                        handshakeResult.AuthenticatorName,
                        handshakeResult.ZeroRttAccepted);
                }
            }
            catch (OperationCanceledException ex) when (!LifetimeToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await CloseConnectionWithErrorAsync(MuxErrorCodes.AuthFailed).ConfigureAwait(false);
                AbortConnection();
                throw new AuthenticationException($"Shark native-mux handshake timed out after {HandshakeTimeout}.", ex);
            }
            catch (AuthenticationException)
            {
                await CloseConnectionWithErrorAsync(MuxErrorCodes.AuthFailed).ConfigureAwait(false);
                AbortConnection();
                throw;
            }
            catch
            {
                await CloseConnectionWithErrorAsync(MuxErrorCodes.ProtocolError).ConfigureAwait(false);
                AbortConnection();
                throw;
            }
        }

        public async Task RunAcceptStreamLoopAsync()
        {
            if (!Initialized)
            {
                throw new InvalidOperationException("Cannot accept proxy streams before authentication completes.");
            }

            var connection = _connection;
            if (connection is null)
            {
                return;
            }

            try
            {
                while (CanRead)
                {
                    ITransportStream stream;
                    try
                    {
                        stream = await connection.AcceptStreamAsync(LifetimeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!CanRead)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (CanRead && Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug(ex, "Native-mux accept loop ended for client {Id} ({Transport})", Id, TransportName);
                        }
                        break;
                    }

                    TrackOperation(HandleProxyStreamAsync(stream));
                }
            }
            finally
            {
                AbortConnection();
            }
        }

        private async Task MonitorControlStreamAsync(ITransportStream controlStream)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                while (CanRead)
                {
                    int read = await controlStream.ReadAsync(scratch.AsMemory(0, 64), LifetimeToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        if (Logger.IsEnabled(LogLevel.Information))
                        {
                            Logger.LogInformation(
                                "Control stream closed cleanly for client {Id} ({Transport})",
                                Id,
                                TransportName);
                        }
                        RemoteDisconnected?.Invoke(this);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!CanRead)
            {
            }
            catch (Exception ex)
            {
                if (CanRead && Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "Control stream ended for client {Id} ({Transport})", Id, TransportName);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
                AbortConnection();
            }
        }

        private async Task HandleProxyStreamAsync(ITransportStream stream)
        {
            await using (stream)
            {
                HostData target;
                try
                {
                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
                    headerCts.CancelAfter(ConnectTimeout);
                    target = await MuxStreamProtocol.ReadConnectRequestAsync(stream.AsStream(), headerCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!CanRead)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug(ex, "Invalid native-mux proxy stream request on client {Id}", Id);
                    }
                    stream.Abort();
                    return;
                }

                if (target.Type == RemoteType.Udp)
                {
                    await HandleUdpStreamAsync(stream).ConfigureAwait(false);
                }
                else
                {
                    await HandleTcpStreamAsync(stream, target).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleTcpStreamAsync(ITransportStream stream, HostData target)
        {
            Socket? remoteSocket = null;
            try
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Native-mux TCP connect -> {Target} on client {Id}", target, Id);
                }

                remoteSocket = await OutboundConnector.ConnectTcpSocketAsync(
                    target.Address,
                    target.Port,
                    ConnectTimeout,
                    LifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!CanRead)
            {
                stream.Abort();
                return;
            }
            catch (Exception ex)
            {
                var status = MapConnectExceptionToStatus(ex);
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "Native-mux TCP connect to {Target} failed ({Status}) on client {Id}", target, status, Id);
                }

                try
                {
                    await MuxStreamProtocol.WriteConnectReplyAsync(stream.AsStream(), status, LifetimeToken)
                        .ConfigureAwait(false);
                    await stream.CompleteWritesAsync(LifetimeToken).ConfigureAwait(false);
                }
                catch
                {
                    stream.Abort();
                }
                return;
            }

            using (remoteSocket)
            {
                try
                {
                    await MuxStreamProtocol.WriteConnectReplyAsync(
                        stream.AsStream(),
                        MuxConnectStatus.Connected,
                        LifetimeToken).ConfigureAwait(false);
                }
                catch
                {
                    stream.Abort();
                    return;
                }

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
                var streamToken = streamCts.Token;

                var uplink = PumpTransportToTcpAsync(stream, remoteSocket, streamCts, streamToken);
                var downlink = PumpTcpToTransportAsync(remoteSocket, stream, streamCts, streamToken);
                await Task.WhenAll(uplink, downlink).ConfigureAwait(false);
            }
        }

        private static async Task PumpTransportToTcpAsync(
            ITransportStream stream,
            Socket remoteSocket,
            CancellationTokenSource streamCts,
            CancellationToken streamToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(TcpPumpBufferSize);
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, TcpPumpBufferSize), streamToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        // Native half-close: propagate FIN to remote TCP socket without cancelling downlink.
                        TryShutdownSend(remoteSocket);
                        return;
                    }

                    ReadOnlyMemory<byte> slice = buffer.AsMemory(0, read);
                    while (!slice.IsEmpty)
                    {
                        int sent = await remoteSocket.SendAsync(slice, SocketFlags.None, streamToken)
                            .ConfigureAwait(false);
                        if (sent == 0)
                        {
                            throw new IOException("Remote TCP socket closed while writing.");
                        }
                        slice = slice[sent..];
                    }
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
            }
            catch
            {
                stream.Abort();
                TryCancel(streamCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static async Task PumpTcpToTransportAsync(
            Socket remoteSocket,
            ITransportStream stream,
            CancellationTokenSource streamCts,
            CancellationToken streamToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(TcpPumpBufferSize);
            try
            {
                while (true)
                {
                    int read = await remoteSocket.ReceiveAsync(
                        buffer.AsMemory(0, TcpPumpBufferSize),
                        SocketFlags.None,
                        streamToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        // Native half-close: send transport stream FIN without cancelling uplink.
                        await stream.CompleteWritesAsync(streamToken).ConfigureAwait(false);
                        return;
                    }

                    await stream.WriteAsync(buffer.AsMemory(0, read), streamToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
            }
            catch
            {
                stream.Abort();
                TryCancel(streamCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async Task HandleUdpStreamAsync(ITransportStream stream)
        {
            int udpId = RandomIdGenerator.NextStreamId(ref _nextUdpStreamId);
            UdpSocketClient udpClient;
            try
            {
                udpClient = OutboundConnector.CreateUdpClient(
                    udpId,
                    ServiceProvider,
                    OperationTimeout,
                    ConnectTimeout,
                    LifetimeToken);
            }
            catch (Exception ex)
            {
                var status = MapConnectExceptionToStatus(ex);
                try
                {
                    await MuxStreamProtocol.WriteConnectReplyAsync(stream.AsStream(), status, LifetimeToken)
                        .ConfigureAwait(false);
                    await stream.CompleteWritesAsync(LifetimeToken).ConfigureAwait(false);
                }
                catch
                {
                    stream.Abort();
                }
                return;
            }

            using (udpClient)
            {
                try
                {
                    await MuxStreamProtocol.WriteConnectReplyAsync(
                        stream.AsStream(),
                        MuxConnectStatus.Connected,
                        LifetimeToken).ConfigureAwait(false);
                }
                catch
                {
                    stream.Abort();
                    return;
                }

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
                var streamToken = streamCts.Token;

                var uplink = PumpTransportToUdpAsync(stream, udpClient, streamCts, streamToken);
                var downlink = PumpUdpToTransportAsync(udpClient, stream, streamCts, streamToken);
                await Task.WhenAll(uplink, downlink).ConfigureAwait(false);
            }
        }

        private static async Task PumpTransportToUdpAsync(
            ITransportStream stream,
            UdpSocketClient udpClient,
            CancellationTokenSource streamCts,
            CancellationToken streamToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(SharkDefaults.MaxUdpDatagramLength);
            try
            {
                Stream rawStream = stream.AsStream();
                while (!streamToken.IsCancellationRequested)
                {
                    int packetLength = await MuxStreamProtocol.ReadUdpDatagramAsync(
                        rawStream,
                        buffer.AsMemory(0, SharkDefaults.MaxUdpDatagramLength),
                        streamToken).ConfigureAwait(false);
                    if (packetLength == 0)
                    {
                        TryCancel(streamCts);
                        return;
                    }

                    await udpClient.WriteAsync(buffer.AsMemory(0, packetLength), streamToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
            }
            catch
            {
                stream.Abort();
                TryCancel(streamCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static async Task PumpUdpToTransportAsync(
            UdpSocketClient udpClient,
            ITransportStream stream,
            CancellationTokenSource streamCts,
            CancellationToken streamToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(SharkDefaults.MaxUdpDatagramLength);
            try
            {
                Stream rawStream = stream.AsStream();
                while (!streamToken.IsCancellationRequested)
                {
                    int packetLength = await udpClient.ReadAsync(
                        buffer.AsMemory(0, SharkDefaults.MaxUdpDatagramLength),
                        streamToken).ConfigureAwait(false);
                    if (packetLength == 0)
                    {
                        await stream.CompleteWritesAsync(streamToken).ConfigureAwait(false);
                        TryCancel(streamCts);
                        return;
                    }

                    await MuxStreamProtocol.WriteUdpDatagramAsync(
                        rawStream,
                        buffer.AsMemory(0, packetLength),
                        streamToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
            }
            catch
            {
                stream.Abort();
                TryCancel(streamCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static MuxConnectStatus MapConnectExceptionToStatus(Exception ex) => ex switch
        {
            SocketException se => MuxStreamProtocol.MapSocketErrorToStatus(se.SocketErrorCode),
            TimeoutException => MuxConnectStatus.TimedOut,
            _ when ex.InnerException is SocketException innerSe => MuxStreamProtocol.MapSocketErrorToStatus(innerSe.SocketErrorCode),
            _ => MuxConnectStatus.GeneralFailure
        };

        private static void TryShutdownSend(Socket socket)
        {
            try
            {
                socket.Shutdown(SocketShutdown.Send);
            }
            catch
            {
            }
        }

        private static void TryCancel(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async ValueTask CloseConnectionWithErrorAsync(long errorCode)
        {
            SetCloseErrorCode(errorCode);
            var connection = _connection;
            if (connection is null)
            {
                return;
            }

            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await connection.CloseAsync(errorCode, closeCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        internal override void AbortConnection()
        {
            base.AbortConnection();
            try
            {
                _controlStream?.Abort();
            }
            catch
            {
            }
        }

        internal override async ValueTask CloseTransportAsync()
        {
            if (Interlocked.Exchange(ref _transportClosed, 1) != 0)
            {
                return;
            }

            ITransportStream? controlStream;
            ITransportConnection? connection;
            lock (_syncRoot)
            {
                controlStream = _controlStream;
                connection = _connection;
                _controlStream = null;
                _connection = null;
            }

            if (controlStream is not null)
            {
                try
                {
                    await controlStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (connection is not null)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await connection.CloseAsync(CloseErrorCode, closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_syncRoot)
                {
                    RemoteDisconnected = null;
                }

                AbortConnection();
                if (Volatile.Read(ref _transportClosed) == 0)
                {
                    try
                    {
                        CloseTransportAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch
                    {
                    }
                }
            }

            base.Dispose(disposing);
        }

        protected override Task<ISocketClient> ConnectToHostCoreAsync(
            int id,
            HostData target,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Native-multiplexed transports handle outbound targets per stream.");

        protected override Task<ISocketClient> ConnectToEndPointCoreAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Native-multiplexed transports handle outbound targets per stream.");

        public override Task<BlockData?> ReadBlockAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports do not use BlockData framing.");

        public override Task WriteBlockAsync(BlockData block, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports do not use BlockData framing.");

        public override Task SendHalfCloseAsync(int id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports use stream CompleteWritesAsync.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports use per-flow ITransportStream instances.");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports use per-flow ITransportStream instances.");

        public override Task FlushAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Native-multiplexed transports use per-flow ITransportStream instances.");
    }
}
