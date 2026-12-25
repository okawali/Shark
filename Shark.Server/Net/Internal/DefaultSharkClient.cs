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
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    /// <summary>
    /// Single-stream framed Shark v9 server client (used for <c>tcp</c> and any <see cref="ITransport"/>
    /// with <see cref="ITransportConnection.SupportsNativeStreamMultiplexing"/> = <c>false</c>).
    /// Supports both 1-RTT and secure anti-replay 0-RTT early-connect handshakes, AEAD header-authenticated
    /// framing via <see cref="TunnelCipherSession"/> + <see cref="SharkFrameIO"/>, and full half-close multiplexing.
    /// </summary>
    internal sealed class DefaultSharkClient : SharkClient
    {
        private readonly IKeyMaterialDeriver _keyMaterialDeriver;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly Lock _syncRoot = new();
        private readonly string _transportName;

        private ITransportConnection? _connection;
        private ITransportStream? _transportStream;
        private Stream? _stream;
        private TunnelCipherSession? _cipherSession;
        private (int StreamId, HostData Host)? _pendingZeroRttConnect;
        private int _transportClosed;

        public override event Action<ISocketClient>? RemoteDisconnected;
        public override string TransportName => _transportName;
        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }
        protected override IAuthenticator Authenticator { get; }

        public DefaultSharkClient(
            ITransportConnection connection,
            string transportName,
            SharkServer server,
            BindingOptions bindingOptions,
            IServiceProvider serviceProvider,
            ILogger<DefaultSharkClient> logger,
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

        /// <summary>
        /// Stream-injected constructor enabling deterministic in-memory protocol testing without sockets.
        /// </summary>
        internal DefaultSharkClient(
            Stream transportStream,
            SharkServer server,
            BindingOptions bindingOptions,
            IServiceProvider serviceProvider,
            ILogger<DefaultSharkClient> logger,
            CancellationToken lifetimeToken,
            string transportName = SharkDefaults.DefaultTransportName)
            : base(server, bindingOptions, lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(transportStream);
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);

            _stream = transportStream;
            _transportName = string.IsNullOrWhiteSpace(transportName) ? SharkDefaults.DefaultTransportName : transportName;
            Logger = logger;
            ServiceProvider = serviceProvider;
            Authenticator = serviceProvider.GetByConfiguration<IAuthenticator>();
            _keyMaterialDeriver = serviceProvider.GetByConfiguration<IKeyMaterialDeriver>();
        }

        internal bool TryDequeueZeroRttConnect(out int streamId, out HostData? host)
        {
            lock (_syncRoot)
            {
                if (_pendingZeroRttConnect is { } pending)
                {
                    _pendingZeroRttConnect = null;
                    streamId = pending.StreamId;
                    host = pending.Host;
                    return true;
                }
            }

            streamId = 0;
            host = null;
            return false;
        }

        public override async Task AuthAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
            handshakeCts.CancelAfter(HandshakeTimeout);

            ISymmetricCipher? sendCipher = null;
            ISymmetricCipher? receiveCipher = null;
            try
            {
                Stream stream = await EnsurePrimaryStreamAsync(handshakeCts.Token).ConfigureAwait(false);
                (sendCipher, receiveCipher) = ServiceProvider.CreateCipherPair();

                string expectedCipherName = sendCipher.Name;
                var ticketManager = ServiceProvider.GetService<ServerZeroRttTicketManager>();
                var replayGuard = ServiceProvider.GetService<ZeroRttReplayGuard>();
                ReadOnlyMemory<byte> channelBinding = _connection?.ChannelBinding ?? ReadOnlyMemory<byte>.Empty;

                using var handshakeResult = await SharkHandshake.ExecuteServerAsync(
                    stream,
                    fallbackSessionId: Id,
                    authenticator: Authenticator,
                    keyMaterialDeriver: _keyMaterialDeriver,
                    expectedCipherName: expectedCipherName,
                    cipherKeySize: sendCipher.KeySize,
                    cipherNonceSize: sendCipher.NonceSize,
                    channelBinding: channelBinding,
                    cipherFactory: () => ServiceProvider.GetByName<ISymmetricCipher>(expectedCipherName),
                    ticketManager: ticketManager,
                    replayGuard: replayGuard,
                    selectSessionId: SelectNegotiatedSessionId,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                // Mutual authentication (1-RTT or verified anti-replay 0-RTT) has succeeded; activate session keys.
                var session = handshakeResult.Keys.CreateServerSession(sendCipher, receiveCipher);
                sendCipher = null;
                receiveCipher = null;

                (int StreamId, HostData Host)? earlyConnect = null;
                if (handshakeResult.ZeroRttAccepted && !handshakeResult.EarlyData.IsEmpty)
                {
                    if (ZeroRttConnectPayload.TryDecode(handshakeResult.EarlyData.Span, out int earlyStreamId, out var earlyHost)
                        && earlyHost is not null)
                    {
                        earlyConnect = (earlyStreamId, earlyHost);
                    }
                    else if (Logger.IsEnabled(LogLevel.Warning))
                    {
                        Logger.LogWarning("Ignoring malformed 0-RTT early connect payload on client {Id}", Id);
                    }
                }

                lock (_syncRoot)
                {
                    if (Disposed)
                    {
                        session.Dispose();
                        throw new ObjectDisposedException(nameof(DefaultSharkClient));
                    }

                    _cipherSession = session;
                    _pendingZeroRttConnect = earlyConnect;
                }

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

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "Authenticated shark client {Id} (transport={Transport}, cipher={Cipher}, auth={Auth}, zeroRtt={ZeroRtt})",
                        Id,
                        TransportName,
                        handshakeResult.CipherName,
                        handshakeResult.AuthenticatorName,
                        handshakeResult.ZeroRttAccepted);
                }
            }
            catch (OperationCanceledException ex) when (!LifetimeToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                SetCloseErrorCode(MuxErrorCodes.AuthFailed);
                AbortConnection();
                throw new AuthenticationException($"Shark handshake timed out after {HandshakeTimeout}.", ex);
            }
            catch (AuthenticationException)
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                SetCloseErrorCode(MuxErrorCodes.AuthFailed);
                AbortConnection();
                throw;
            }
            catch
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                SetCloseErrorCode(MuxErrorCodes.ProtocolError);
                AbortConnection();
                throw;
            }
        }

        private async ValueTask<Stream> EnsurePrimaryStreamAsync(CancellationToken cancellationToken)
        {
            if (_stream is not null)
            {
                return _stream;
            }

            var connection = _connection ?? throw new ObjectDisposedException(nameof(DefaultSharkClient));
            var acceptedStream = await connection.AcceptStreamAsync(cancellationToken).ConfigureAwait(false);
            lock (_syncRoot)
            {
                if (Disposed)
                {
                    acceptedStream.Abort();
                    throw new ObjectDisposedException(nameof(DefaultSharkClient));
                }

                _transportStream = acceptedStream;
                _stream = acceptedStream.AsStream();
                return _stream;
            }
        }

        public override async Task<BlockData?> ReadBlockAsync(CancellationToken cancellationToken = default)
        {
            if (!Initialized)
            {
                throw new InvalidOperationException("Cannot read encrypted blocks before authentication completes.");
            }

            var stream = _stream;
            var session = _cipherSession;
            if (Disposed || stream is null || session is null)
            {
                return null;
            }

            using var linkedCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? LifetimeToken;

            try
            {
                BlockData? block = await SharkFrameIO.ReadEncryptedBlockAsync(
                    stream,
                    session,
                    SharkDefaults.MaximumBlockLength,
                    effectiveToken).ConfigureAwait(false);

                if (block is null)
                {
                    CloseConnectionCleanly();
                    return null;
                }

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Receive {Block} on client {Id}", block.Value, Id);
                }

                return block;
            }
            catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is CryptographicException or SharkException)
            {
                Logger.LogWarning(ex, "Integrity or framing failure on shark client {Id}; closing tunnel", Id);
                SetCloseErrorCode(MuxErrorCodes.ProtocolError);
                AbortConnection();
                throw;
            }
            catch
            {
                AbortConnection();
                throw;
            }
        }

        public override async Task WriteBlockAsync(BlockData block, CancellationToken cancellationToken = default)
        {
            if (!Initialized)
            {
                throw new InvalidOperationException("Cannot write encrypted blocks before authentication completes.");
            }

            var stream = _stream;
            var session = _cipherSession;
            if (Disposed || stream is null || session is null)
            {
                throw new SharkException("Shark connection is closed.");
            }

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
            writeCts.CancelAfter(OperationTimeout);

            try
            {
                await SharkFrameIO.WriteEncryptedBlockAsync(
                    stream,
                    session,
                    block,
                    _writeLock,
                    flush: true,
                    writeCts.Token).ConfigureAwait(false);

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Write {Block} on client {Id}", block, Id);
                }
            }
            catch (OperationCanceledException ex) when (!LifetimeToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Logger.LogWarning("Shark write timed out after {Timeout} for client {Id}", OperationTimeout, Id);
                AbortConnection();
                throw new SharkException($"Shark write timed out after {OperationTimeout}", ex);
            }
            catch (OperationCanceledException ex) when (LifetimeToken.IsCancellationRequested)
            {
                throw new SharkException("Shark connection was closed.", ex);
            }
            catch
            {
                AbortConnection();
                throw;
            }
        }

        protected override async Task<ISocketClient> ConnectToHostCoreAsync(
            int id,
            HostData target,
            CancellationToken cancellationToken)
        {
            ISocketClient socketClient;
            if (target.Type == RemoteType.Udp)
            {
                socketClient = OutboundConnector.CreateUdpClient(
                    id,
                    ServiceProvider,
                    OperationTimeout,
                    ConnectTimeout,
                    LifetimeToken);
            }
            else
            {
                Socket socket = await OutboundConnector.ConnectTcpSocketAsync(
                    target.Address,
                    target.Port,
                    ConnectTimeout,
                    cancellationToken).ConfigureAwait(false);
                socketClient = OutboundConnector.CreateTcpSocketClient(id, socket, ServiceProvider, LifetimeToken);
            }

            if (!TryAddRemoteClient(socketClient))
            {
                socketClient.Dispose();
                throw new SharkException($"A remote client with id {socketClient.Id} already exists.");
            }

            return socketClient;
        }

        protected override async Task<ISocketClient> ConnectToEndPointCoreAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type,
            CancellationToken cancellationToken)
        {
            ISocketClient socketClient;
            if (type == RemoteType.Udp)
            {
                socketClient = OutboundConnector.CreateUdpClient(
                    id,
                    ServiceProvider,
                    OperationTimeout,
                    ConnectTimeout,
                    LifetimeToken);
            }
            else
            {
                Socket socket = await OutboundConnector.ConnectTcpSocketAsync(
                    endPoint,
                    ConnectTimeout,
                    cancellationToken).ConfigureAwait(false);
                socketClient = OutboundConnector.CreateTcpSocketClient(id, socket, ServiceProvider, LifetimeToken);
            }

            if (!TryAddRemoteClient(socketClient))
            {
                socketClient.Dispose();
                throw new SharkException($"A remote client with id {socketClient.Id} already exists.");
            }

            return socketClient;
        }

        public override Task FlushAsync(CancellationToken cancellationToken = default)
        {
            var stream = _stream ?? throw new ObjectDisposedException(nameof(DefaultSharkClient));
            if (!cancellationToken.CanBeCanceled)
            {
                return stream.FlushAsync(LifetimeToken);
            }
            return FlushLinkedAsync(stream, cancellationToken);
        }

        private async Task FlushLinkedAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
            await stream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var stream = _stream ?? throw new ObjectDisposedException(nameof(DefaultSharkClient));
            int read;
            if (!cancellationToken.CanBeCanceled)
            {
                read = await stream.ReadAsync(buffer, LifetimeToken).ConfigureAwait(false);
            }
            else
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
                read = await stream.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
            }

            if (read == 0)
            {
                CloseConnectionCleanly();
            }
            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var stream = _stream ?? throw new ObjectDisposedException(nameof(DefaultSharkClient));
            if (!cancellationToken.CanBeCanceled)
            {
                return stream.WriteAsync(buffer, LifetimeToken);
            }
            return WriteLinkedAsync(stream, buffer, cancellationToken);
        }

        private async ValueTask WriteLinkedAsync(Stream stream, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken);
            await stream.WriteAsync(buffer, linkedCts.Token).ConfigureAwait(false);
        }

        private void CloseConnectionCleanly()
        {
            AbortConnection();
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("Shark client {Id} ({Transport}) closed cleanly (EOF)", Id, TransportName);
            }
            RemoteDisconnected?.Invoke(this);
        }

        internal override void AbortConnection()
        {
            base.AbortConnection();
            try
            {
                _transportStream?.Abort();
            }
            catch (Exception)
            {
            }
        }

        internal override async ValueTask CloseTransportAsync()
        {
            if (Interlocked.Exchange(ref _transportClosed, 1) != 0)
            {
                return;
            }

            ITransportStream? transportStream;
            ITransportConnection? connection;
            Stream? rawStream;

            lock (_syncRoot)
            {
                transportStream = _transportStream;
                connection = _connection;
                rawStream = _connection is null ? _stream : null;
                _transportStream = null;
                _connection = null;
                _stream = null;
            }

            if (transportStream is not null)
            {
                try
                {
                    await transportStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (connection is not null)
            {
                try
                {
                    await connection.CloseAsync(CloseErrorCode).ConfigureAwait(false);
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
            else if (rawStream is not null)
            {
                try
                {
                    await rawStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            TunnelCipherSession? sessionToDispose = null;

            lock (_syncRoot)
            {
                if (Disposed)
                {
                    return;
                }

                if (disposing)
                {
                    sessionToDispose = _cipherSession;
                    _cipherSession = null;
                    _pendingZeroRttConnect = null;
                    RemoteDisconnected = null;
                }
            }

            if (disposing)
            {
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
                sessionToDispose?.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
