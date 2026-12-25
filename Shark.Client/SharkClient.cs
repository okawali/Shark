using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Client.Net;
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Shark.Client
{
    /// <summary>
    /// Unified, transport-agnostic Shark v9 tunnel client backed by a pluggable <see cref="ITransport"/>
    /// (built-in <c>"tcp"</c>, <c>Shark.Quic</c> <c>"quic"</c>, or any third-party transport plugin).
    /// Supports both single-stream framed AEAD multiplexing (with 0-RTT <c>ZeroRttConnectPayload</c>,
    /// bounded per-stream channels, and event-driven <c>DISCONNECT</c> batching) and native multi-stream
    /// transports (with 0-RTT Control Stream 0 channel-bound handshake + immediate per-flow <see cref="MuxStreamProtocol"/> streams).
    /// </summary>
    [SkipLocalsInit]
    public class SharkClient : ITunnelClient
    {
        private readonly ProxyRemoteOptions _remoteOptions;
        private readonly ITransport _transport;
        private readonly TimeSpan _maxWaitTime;
        private readonly TimeSpan _handshakeTimeout;
        private readonly TimeSpan _connectTimeout;
        private readonly SemaphoreSlim _writeSemaphore = new(1, 1);
        private readonly CancellationTokenSource _lifetimeCancellation = new();
        private readonly Channel<int> _disconnectChannel;
        private readonly ConcurrentDictionary<int, ISocketClient> _remoteClients = new();
        private readonly ConcurrentDictionary<int, TcpTunnelStream> _streams = new();
        private readonly Lock _stateLock = new();
        private readonly IKeyMaterialDeriver _keyMaterialDeriver;
        private readonly IAuthenticator _authenticator;
        private readonly ClientZeroRttSessionCache? _zeroRttCache;

        private ITransportConnection? _connection;
        private ITransportStream? _primaryStream; // Single stream on TCP, or Control Stream 0 on native-mux transports
        private TunnelCipherSession? _cipherSession;
        private string? _serverCacheKey;
        private Task? _disconnectLoopTask;
        private Task? _readLoopTask;
        private Task? _idleMonitorTask;

        private int _activeLeases;
        private long _idleDeadlineTicks;
        private int _closing;
        private int _transportAborted;
        private int _tunnelClosedNotified;
        private int _disposeState;
        private int _resourcesDisposed;

        public IDictionary<int, ISocketClient> RemoteClients => _remoteClients;
        public string TransportName => _transport.Name;
        public bool SupportsNativeStreamMultiplexing => _connection?.SupportsNativeStreamMultiplexing ?? _transport.SupportsNativeStreamMultiplexing;
        public int Id { get; private set; }
        public bool Initialized { get; private set; }
        public ILogger Logger { get; }
        public IServiceProvider ServiceProvider { get; }
        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public bool CanRead => !Disposed && !_lifetimeCancellation.IsCancellationRequested && Volatile.Read(ref _transportAborted) == 0;
        public int ActiveStreamCount => Volatile.Read(ref _activeLeases);
        public bool IsHealthy => Initialized && CanRead && Volatile.Read(ref _closing) == 0;

#pragma warning disable CS0067
        public event Action<ISocketClient>? RemoteDisconnected;
#pragma warning restore CS0067

        event Action<ITunnelClient>? ITunnelClient.TunnelClosed
        {
            add => _tunnelClosed += value;
            remove => _tunnelClosed -= value;
        }

        private event Action<ITunnelClient>? _tunnelClosed;

        public SharkClient(IServiceProvider serviceProvider, ILogger<SharkClient> logger)
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);

            ServiceProvider = serviceProvider;
            Logger = logger;
            Id = RandomIdGenerator.NewId();

            _disconnectChannel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            _remoteOptions = serviceProvider.GetService<IOptions<ProxyRemoteOptions>>()?.Value ?? new ProxyRemoteOptions();
            _transport = serviceProvider.GetByName<ITransport>(_remoteOptions.Transport);
            _keyMaterialDeriver = serviceProvider.GetByConfiguration<IKeyMaterialDeriver>();
            _authenticator = serviceProvider.GetByConfiguration<IAuthenticator>();
            _zeroRttCache = serviceProvider.GetService<ClientZeroRttSessionCache>();

            var configuration = serviceProvider.GetService<IConfiguration>();
            int maxWaitSeconds = _remoteOptions.MaxWaitTimeSeconds;
            if (maxWaitSeconds <= 0)
            {
                if (!int.TryParse(configuration?["shark:maxWaitTime"] ?? configuration?["client:maxWaitTime"], out maxWaitSeconds)
                    || maxWaitSeconds <= 0)
                {
                    maxWaitSeconds = SharkDefaults.DefaultMaxWaitTime / 1000;
                }
            }

            int handshakeSeconds = _remoteOptions.HandshakeTimeoutSeconds > 0
                ? _remoteOptions.HandshakeTimeoutSeconds
                : SharkDefaults.DefaultHandshakeTimeout / 1000;

            _maxWaitTime = TimeSpan.FromSeconds(maxWaitSeconds);
            _handshakeTimeout = TimeSpan.FromSeconds(handshakeSeconds);
            _connectTimeout = TimeSpan.FromSeconds(Math.Max(handshakeSeconds, Math.Min(SharkDefaults.DefaultConnectTimeout / 1000, maxWaitSeconds)));
        }

        private ISymmetricCipher CreateTransientCipher() => ServiceProvider.GetByConfiguration<ISymmetricCipher>();

        private string BuildServerCacheKey(ServerEndpoint remote)
        {
            return $"{_transport.Name.Trim().ToLowerInvariant()}://{remote.ToString().ToLowerInvariant()}";
        }

        private string EffectiveServerCacheKey => _serverCacheKey ?? BuildServerCacheKey(_remoteOptions.Remote);

        public bool TryAcquireLease()
        {
            lock (_stateLock)
            {
                if (Disposed || !Initialized || !CanRead || _closing != 0)
                {
                    return false;
                }

                _activeLeases++;
                _idleDeadlineTicks = 0;
                return true;
            }
        }

        public void ReleaseLease()
        {
            lock (_stateLock)
            {
                if (_activeLeases > 0)
                {
                    _activeLeases--;
                }

                if (_activeLeases == 0 && !Disposed && _closing == 0)
                {
                    _idleDeadlineTicks = Environment.TickCount64 + (long)_maxWaitTime.TotalMilliseconds;
                }
            }
        }

        async Task ITunnelClient.ConnectAndAuthenticateAsync(ServerEndpoint remote, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(remote);
            remote.Validate();

            await ConnectTransportAsync(remote, cancellationToken).ConfigureAwait(false);
            await AuthAsync(cancellationToken).ConfigureAwait(false);

            StartRuntimeLoops();
        }

        async Task<TunnelOpenResult> ITunnelClient.ConnectAndOpenFirstStreamAsync(
            ServerEndpoint remote,
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            Action<ITunnelClient>? onAuthenticated,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(remote);
            ArgumentNullException.ThrowIfNull(target);
            remote.Validate();
            target.Validate();

            await ConnectTransportAsync(remote, cancellationToken).ConfigureAwait(false);

            if (_connection!.SupportsNativeStreamMultiplexing)
            {
                return await ConnectAndOpenFirstMuxStreamAsync(
                    streamId,
                    target,
                    connectTimeout,
                    onAuthenticated,
                    cancellationToken).ConfigureAwait(false);
            }

            return await ConnectAndOpenFirstFramedStreamAsync(
                streamId,
                target,
                connectTimeout,
                onAuthenticated,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<TunnelOpenResult> ConnectAndOpenFirstFramedStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            Action<ITunnelClient>? onAuthenticated,
            CancellationToken cancellationToken)
        {
            ISymmetricCipher? sendCipher = null;
            ISymmetricCipher? receiveCipher = null;
            TcpTunnelStream? firstStream = null;
            bool zeroRttAccepted;

            try
            {
                await EnsurePrimaryStreamAsync(cancellationToken).ConfigureAwait(false);
                (sendCipher, receiveCipher) = ServiceProvider.CreateCipherPair();

                string cacheKey = EffectiveServerCacheKey;
                bool canZeroRtt = SharkHandshake.CanAttemptZeroRtt(_authenticator, _zeroRttCache, cacheKey);
                byte[] earlyPayload = canZeroRtt
                    ? ZeroRttConnectPayload.Encode(streamId, target)
                    : [];

                // Register the stream BEFORE the handshake completes so 0-RTT CONNECTED/DATA frames can never race.
                firstStream = new TcpTunnelStream(this, streamId, target.Type);
                if (!_streams.TryAdd(streamId, firstStream))
                {
                    throw new SharkException($"Duplicate stream id {streamId} on tunnel {Id}.");
                }

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
                handshakeCts.CancelAfter(_handshakeTimeout);

                using var result = await SharkHandshake.ExecuteClientAsync(
                    _primaryStream!.AsStream(),
                    Id,
                    _authenticator,
                    _keyMaterialDeriver,
                    sendCipher.Name,
                    sendCipher.KeySize,
                    sendCipher.NonceSize,
                    channelBinding: _connection!.ChannelBinding,
                    enableZeroRtt: canZeroRtt,
                    earlyData: earlyPayload,
                    cipherFactory: CreateTransientCipher,
                    zeroRttCache: _zeroRttCache,
                    serverCacheKey: cacheKey,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                Id = result.SessionId;
                _cipherSession = result.Keys.CreateClientSession(sendCipher, receiveCipher);
                sendCipher = null;
                receiveCipher = null;
                zeroRttAccepted = result.ZeroRttAccepted;
                Initialized = true;

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "Tunnel {Id} ({Transport}) authenticated (cipher={Cipher}, auth={Auth}, 0-RTT={ZeroRtt})",
                        Id,
                        TransportName,
                        result.CipherName,
                        result.AuthenticatorName,
                        zeroRttAccepted);
                }

                StartRuntimeLoops();
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                firstStream?.CloseLocal(sendDisconnect: false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw new TunnelTransportException($"Shark handshake timed out after {_handshakeTimeout}.", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                firstStream?.CloseLocal(sendDisconnect: false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw new TunnelTransportException($"Shark handshake failed: {ex.Message}", ex);
            }
            catch
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                firstStream?.CloseLocal(sendDisconnect: false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw;
            }

            // Publish authenticated tunnel to pool immediately (caller holds the first lease).
            onAuthenticated?.Invoke(this);

            // If 0-RTT was not attempted or fell back to 1-RTT (e.g. cold 'none' auth or rotated ticket),
            // transparently send CONNECT over the newly authenticated tunnel.
            if (!zeroRttAccepted)
            {
                try
                {
                    await ProxyToAsync(streamId, target, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    firstStream.CloseLocal(sendDisconnect: false);
                    AbortTransport(MuxErrorCodes.ProtocolError);
                    throw new TunnelTransportException($"Failed to send CONNECT for stream {streamId} on tunnel {Id}.", ex);
                }
                catch
                {
                    firstStream.CloseLocal(sendDisconnect: false);
                    throw;
                }
            }

            return await AwaitFramedStreamConnectAsync(firstStream, connectTimeout, cancellationToken).ConfigureAwait(false);
        }

        private async Task<TunnelOpenResult> ConnectAndOpenFirstMuxStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            Action<ITunnelClient>? onAuthenticated,
            CancellationToken cancellationToken)
        {
            ITransportStream? earlyDataStream = null;
            bool zeroRttAccepted;

            try
            {
                await EnsurePrimaryStreamAsync(cancellationToken).ConfigureAwait(false);

                string cipherName;
                int cipherKeySize;
                int cipherNonceSize;
                using (var probeCipher = ServiceProvider.GetByConfiguration<ISymmetricCipher>())
                {
                    cipherName = probeCipher.Name;
                    cipherKeySize = probeCipher.KeySize;
                    cipherNonceSize = probeCipher.NonceSize;
                }

                string cacheKey = EffectiveServerCacheKey;
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
                handshakeCts.CancelAfter(_handshakeTimeout);

                using var pending = await SharkHandshake.BeginClientZeroRttAsync(
                    _primaryStream!.AsStream(),
                    Id,
                    _authenticator,
                    _keyMaterialDeriver,
                    cipherName,
                    cipherKeySize,
                    cipherNonceSize,
                    channelBinding: _connection!.ChannelBinding,
                    enableZeroRtt: true,
                    earlyData: ReadOnlyMemory<byte>.Empty,
                    cipherFactory: CreateTransientCipher,
                    zeroRttCache: _zeroRttCache,
                    serverCacheKey: cacheKey,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                // True 0-RTT on native-multiplexed transports: immediately open Data Stream 4 and write
                // the CONNECT request in the very same first flight before waiting 1 RTT for SERVER_HELLO!
                if (pending.SentZeroRtt)
                {
                    earlyDataStream = await _connection.OpenStreamAsync(handshakeCts.Token).ConfigureAwait(false);
                    await MuxStreamProtocol.WriteConnectRequestAsync(
                        earlyDataStream.AsStream(),
                        target,
                        handshakeCts.Token).ConfigureAwait(false);
                }

                using var result = await pending.CompleteAsync(handshakeCts.Token).ConfigureAwait(false);
                Id = result.SessionId;
                zeroRttAccepted = result.ZeroRttAccepted;
                Initialized = true;

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "Tunnel {Id} ({Transport}) authenticated (auth={Auth}, 0-RTT={ZeroRtt})",
                        Id,
                        TransportName,
                        result.AuthenticatorName,
                        zeroRttAccepted);
                }

                StartRuntimeLoops();
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(earlyDataStream, abort: true).ConfigureAwait(false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw new TunnelTransportException($"Shark {TransportName} handshake timed out after {_handshakeTimeout}.", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(earlyDataStream, abort: true).ConfigureAwait(false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw new TunnelTransportException($"Shark {TransportName} handshake failed: {ex.Message}", ex);
            }
            catch
            {
                await DisposeTransportStreamQuietlyAsync(earlyDataStream, abort: true).ConfigureAwait(false);
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw;
            }

            // Publish authenticated tunnel to pool immediately (caller holds the first lease).
            onAuthenticated?.Invoke(this);

            if (earlyDataStream is not null)
            {
                return await CompleteEarlyMuxStreamAsync(
                    earlyDataStream,
                    streamId,
                    target,
                    zeroRttAccepted,
                    connectTimeout,
                    cancellationToken).ConfigureAwait(false);
            }

            return await OpenMuxStreamAsync(streamId, target, connectTimeout, cancellationToken).ConfigureAwait(false);
        }

        private async Task<TunnelOpenResult> CompleteEarlyMuxStreamAsync(
            ITransportStream earlyStream,
            int streamId,
            HostData target,
            bool zeroRttAccepted,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            connectCts.CancelAfter(connectTimeout);

            try
            {
                var status = await MuxStreamProtocol.ReadConnectReplyAsync(earlyStream.AsStream(), connectCts.Token)
                    .ConfigureAwait(false);

                if (status != MuxConnectStatus.Connected)
                {
                    await DisposeTransportStreamQuietlyAsync(earlyStream, abort: false).ConfigureAwait(false);
                    return TunnelOpenResult.Failure(status);
                }

                return TunnelOpenResult.Success(new MuxTunnelStream(streamId, target.Type, earlyStream));
            }
            catch (Exception ex) when (!zeroRttAccepted && CanRead && ex is not OperationCanceledException)
            {
                // If the server rejected the early stream during a 1-RTT fallback, transparently reopen a fresh stream.
                await DisposeTransportStreamQuietlyAsync(earlyStream, abort: true).ConfigureAwait(false);
                return await OpenMuxStreamAsync(streamId, target, connectTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(earlyStream, abort: true).ConfigureAwait(false);
                return TunnelOpenResult.Failure(MuxConnectStatus.TimedOut);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(earlyStream, abort: true).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException ex)
            {
                await DisposeTransportStreamQuietlyAsync(earlyStream, abort: true).ConfigureAwait(false);
                throw new TunnelTransportException($"Tunnel {Id} closed while opening stream {streamId}.", ex);
            }
            catch (Exception ex)
            {
                await DisposeTransportStreamQuietlyAsync(earlyStream, abort: true).ConfigureAwait(false);
                return ClassifyMuxStreamError(ex, streamId);
            }
        }

        public async Task AuthAsync(CancellationToken cancellationToken = default)
        {
            if (_connection is null)
            {
                throw new InvalidOperationException("Transport connection must be established before calling AuthAsync.");
            }

            await EnsurePrimaryStreamAsync(cancellationToken).ConfigureAwait(false);

            ISymmetricCipher? sendCipher = null;
            ISymmetricCipher? receiveCipher = null;
            try
            {
                string cipherName;
                int cipherKeySize;
                int cipherNonceSize;

                if (_connection.SupportsNativeStreamMultiplexing)
                {
                    using var probeCipher = ServiceProvider.GetByConfiguration<ISymmetricCipher>();
                    cipherName = probeCipher.Name;
                    cipherKeySize = probeCipher.KeySize;
                    cipherNonceSize = probeCipher.NonceSize;
                }
                else
                {
                    (sendCipher, receiveCipher) = ServiceProvider.CreateCipherPair();
                    cipherName = sendCipher.Name;
                    cipherKeySize = sendCipher.KeySize;
                    cipherNonceSize = sendCipher.NonceSize;
                }

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
                handshakeCts.CancelAfter(_handshakeTimeout);

                string cacheKey = EffectiveServerCacheKey;
                using var result = await SharkHandshake.ExecuteClientAsync(
                    _primaryStream!.AsStream(),
                    Id,
                    _authenticator,
                    _keyMaterialDeriver,
                    cipherName,
                    cipherKeySize,
                    cipherNonceSize,
                    channelBinding: _connection.ChannelBinding,
                    enableZeroRtt: false,
                    earlyData: ReadOnlyMemory<byte>.Empty,
                    cipherFactory: CreateTransientCipher,
                    zeroRttCache: _zeroRttCache,
                    serverCacheKey: cacheKey,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                Id = result.SessionId;
                if (!_connection.SupportsNativeStreamMultiplexing)
                {
                    _cipherSession = result.Keys.CreateClientSession(sendCipher!, receiveCipher!);
                    sendCipher = null;
                    receiveCipher = null;
                    _disconnectLoopTask ??= RunDisconnectLoopAsync();
                }

                Initialized = true;

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation(
                        "Tunnel {Id} ({Transport}) authenticated (cipher={Cipher}, auth={Auth})",
                        Id,
                        TransportName,
                        result.CipherName,
                        result.AuthenticatorName);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw new SharkException($"Shark handshake timed out after {_handshakeTimeout}.", ex);
            }
            catch
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw;
            }
        }

        public async Task<BlockData> FastConnectAsync(int id, HostData hostData, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hostData);
            hostData.Validate();

            if (_connection is null)
            {
                throw new InvalidOperationException("Transport connection must be established before calling FastConnectAsync.");
            }

            if (_connection.SupportsNativeStreamMultiplexing)
            {
                throw new NotSupportedException(
                    "Block-based FastConnectAsync applies to single-stream framed transports; native-multiplexed transports use ConnectAndOpenFirstStreamAsync.");
            }

            await EnsurePrimaryStreamAsync(cancellationToken).ConfigureAwait(false);

            ISymmetricCipher? sendCipher = null;
            ISymmetricCipher? receiveCipher = null;
            bool zeroRttAccepted;
            try
            {
                (sendCipher, receiveCipher) = ServiceProvider.CreateCipherPair();
                string cacheKey = EffectiveServerCacheKey;
                bool canZeroRtt = SharkHandshake.CanAttemptZeroRtt(_authenticator, _zeroRttCache, cacheKey);
                byte[] earlyPayload = canZeroRtt
                    ? ZeroRttConnectPayload.Encode(id, hostData)
                    : [];

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
                handshakeCts.CancelAfter(_handshakeTimeout);

                using var result = await SharkHandshake.ExecuteClientAsync(
                    _primaryStream!.AsStream(),
                    Id,
                    _authenticator,
                    _keyMaterialDeriver,
                    sendCipher.Name,
                    sendCipher.KeySize,
                    sendCipher.NonceSize,
                    channelBinding: _connection.ChannelBinding,
                    enableZeroRtt: canZeroRtt,
                    earlyData: earlyPayload,
                    cipherFactory: CreateTransientCipher,
                    zeroRttCache: _zeroRttCache,
                    serverCacheKey: cacheKey,
                    cancellationToken: handshakeCts.Token).ConfigureAwait(false);

                Id = result.SessionId;
                _cipherSession = result.Keys.CreateClientSession(sendCipher, receiveCipher);
                sendCipher = null;
                receiveCipher = null;
                zeroRttAccepted = result.ZeroRttAccepted;
                Initialized = true;
                _disconnectLoopTask ??= RunDisconnectLoopAsync();
            }
            catch
            {
                sendCipher?.Dispose();
                receiveCipher?.Dispose();
                AbortTransport(MuxErrorCodes.AuthFailed);
                throw;
            }

            if (!zeroRttAccepted)
            {
                await ProxyToAsync(id, hostData, cancellationToken).ConfigureAwait(false);
            }

            var reply = await ReadBlockAsync(cancellationToken).ConfigureAwait(false);
            if (reply is null)
            {
                throw new SharkException("Tunnel closed before receiving FastConnect reply block.");
            }

            return reply.Value;
        }

        private void StartRuntimeLoops()
        {
            lock (_stateLock)
            {
                if (_activeLeases == 0)
                {
                    _idleDeadlineTicks = Environment.TickCount64 + (long)_maxWaitTime.TotalMilliseconds;
                }
            }

            if (_connection!.SupportsNativeStreamMultiplexing)
            {
                _readLoopTask ??= MonitorControlStreamAsync();
            }
            else
            {
                _disconnectLoopTask ??= RunDisconnectLoopAsync();
                _readLoopTask ??= RunDemuxLoopAsync();
            }

            _idleMonitorTask ??= RunIdleMonitorAsync();
        }

        private async Task EnsurePrimaryStreamAsync(CancellationToken cancellationToken)
        {
            if (_primaryStream is not null)
            {
                return;
            }

            _primaryStream = await _connection!.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        }

        Task<TunnelOpenResult> ITunnelClient.OpenStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(target);
            target.Validate();

            if (!Initialized || !CanRead || _connection is null)
            {
                throw new TunnelTransportException($"Tunnel {Id} is not connected.");
            }

            if (_connection.SupportsNativeStreamMultiplexing)
            {
                return OpenMuxStreamAsync(streamId, target, connectTimeout, cancellationToken);
            }

            return OpenFramedStreamAsync(streamId, target, connectTimeout, cancellationToken);
        }

        private async Task<TunnelOpenResult> OpenFramedStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            var stream = new TcpTunnelStream(this, streamId, target.Type);
            if (!_streams.TryAdd(streamId, stream))
            {
                throw new SharkException($"Duplicate stream id {streamId} on tunnel {Id}.");
            }

            try
            {
                await ProxyToAsync(streamId, target, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                stream.CloseLocal(sendDisconnect: false);
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Failed to send CONNECT for stream {streamId} on tunnel {Id}.", ex);
            }
            catch
            {
                stream.CloseLocal(sendDisconnect: false);
                throw;
            }

            return await AwaitFramedStreamConnectAsync(stream, connectTimeout, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<TunnelOpenResult> AwaitFramedStreamConnectAsync(
            TcpTunnelStream stream,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            try
            {
                var status = await stream.WaitConnectAsync(connectTimeout, cancellationToken).ConfigureAwait(false);
                if (status != MuxConnectStatus.Connected)
                {
                    stream.CloseLocal(sendDisconnect: false);
                    return TunnelOpenResult.Failure(status);
                }

                return TunnelOpenResult.Success(stream);
            }
            catch (TimeoutException)
            {
                // Single-stream connect timeout MUST NOT retire a healthy multiplexed tunnel!
                stream.CloseLocal(sendDisconnect: true);
                return TunnelOpenResult.Failure(MuxConnectStatus.TimedOut);
            }
            catch (TunnelTransportException)
            {
                stream.CloseLocal(sendDisconnect: false);
                throw;
            }
            catch (OperationCanceledException)
            {
                stream.CloseLocal(sendDisconnect: true);
                throw;
            }
        }

        private async Task<TunnelOpenResult> OpenMuxStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            ITransportStream? nativeStream = null;
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            connectCts.CancelAfter(connectTimeout);

            try
            {
                nativeStream = await _connection!.OpenStreamAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Failed to open native stream on tunnel {Id}: {ex.Message}", ex);
            }

            try
            {
                await MuxStreamProtocol.WriteConnectRequestAsync(nativeStream.AsStream(), target, connectCts.Token)
                    .ConfigureAwait(false);
                var status = await MuxStreamProtocol.ReadConnectReplyAsync(nativeStream.AsStream(), connectCts.Token)
                    .ConfigureAwait(false);

                if (status != MuxConnectStatus.Connected)
                {
                    await DisposeTransportStreamQuietlyAsync(nativeStream, abort: false).ConfigureAwait(false);
                    return TunnelOpenResult.Failure(status);
                }

                var muxStream = new MuxTunnelStream(streamId, target.Type, nativeStream);
                nativeStream = null;
                return TunnelOpenResult.Success(muxStream);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(nativeStream, abort: true).ConfigureAwait(false);
                return TunnelOpenResult.Failure(MuxConnectStatus.TimedOut);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await DisposeTransportStreamQuietlyAsync(nativeStream, abort: true).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException ex)
            {
                await DisposeTransportStreamQuietlyAsync(nativeStream, abort: true).ConfigureAwait(false);
                throw new TunnelTransportException($"Tunnel {Id} closed while opening stream {streamId}.", ex);
            }
            catch (Exception ex)
            {
                await DisposeTransportStreamQuietlyAsync(nativeStream, abort: true).ConfigureAwait(false);
                return ClassifyMuxStreamError(ex, streamId);
            }
        }

        private TunnelOpenResult ClassifyMuxStreamError(Exception ex, int streamId)
        {
            if (ex is SharkException && CanRead)
            {
                return TunnelOpenResult.Failure(MuxConnectStatus.GeneralFailure);
            }

            // Distinguish single-stream aborts from connection-level failures without depending on System.Net.Quic.
            bool connectionLevelFailure = !CanRead
                || ex.Message.Contains("Connection", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("idle", StringComparison.OrdinalIgnoreCase);

            if (connectionLevelFailure)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Tunnel {Id} failed on stream {streamId}: {ex.Message}", ex);
            }

            return TunnelOpenResult.Failure(MuxConnectStatus.GeneralFailure);
        }

        public async Task ProxyToAsync(int id, HostData hostData, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hostData);
            hostData.Validate();

            byte[] hostJson = JsonSerializer.SerializeToUtf8Bytes(hostData);
            var block = new BlockData
            {
                Id = id,
                Type = BlockType.CONNECT,
                Data = hostJson
            };

            await WriteBlockAsync(block, cancellationToken).ConfigureAwait(false);
        }

        public Task SendHalfCloseAsync(int id, CancellationToken cancellationToken = default)
        {
            var block = new BlockData
            {
                Id = id,
                Type = BlockType.HALF_CLOSE,
                Data = Memory<byte>.Empty
            };

            return WriteBlockAsync(block, cancellationToken);
        }

        public void RemoveRemoteClient(int id)
        {
            _remoteClients.TryRemove(id, out _);
            if (_streams.TryRemove(id, out var stream))
            {
                stream.CloseLocal(sendDisconnect: false);
            }

            if (Initialized && CanRead && !SupportsNativeStreamMultiplexing)
            {
                _disconnectChannel.Writer.TryWrite(id);
            }
        }

        internal void UnregisterStream(int streamId, bool notifyServer)
        {
            _streams.TryRemove(streamId, out _);
            _remoteClients.TryRemove(streamId, out _);

            if (notifyServer && Initialized && CanRead && !SupportsNativeStreamMultiplexing)
            {
                _disconnectChannel.Writer.TryWrite(streamId);
            }
        }

        public async Task<BlockData?> ReadBlockAsync(CancellationToken cancellationToken = default)
        {
            if (_primaryStream is null || _cipherSession is null)
            {
                throw new InvalidOperationException("Framed tunnel is not authenticated.");
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            try
            {
                return await SharkFrameIO.ReadEncryptedBlockAsync(
                    _primaryStream.AsStream(),
                    _cipherSession,
                    SharkDefaults.MaximumBlockLength,
                    linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (_lifetimeCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TunnelTransportException("Tunnel connection was closed.", ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Tunnel read failed: {ex.Message}", ex);
            }
        }

        public Task WriteBlockAsync(BlockData block, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteStreamBlockAsync(block);
        }

        /// <summary>
        /// Writes an encrypted frame under the tunnel write lock using only tunnel lifetime + write timeout
        /// cancellation so cancelling an individual stream can never corrupt mid-frame tunnel framing/nonce state.
        /// </summary>
        internal async Task WriteStreamBlockAsync(BlockData block)
        {
            if (_primaryStream is null || _cipherSession is null)
            {
                throw new TunnelTransportException("Framed tunnel is not authenticated.");
            }

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            writeCts.CancelAfter(_maxWaitTime);

            try
            {
                await SharkFrameIO.WriteEncryptedBlockAsync(
                    _primaryStream.AsStream(),
                    _cipherSession,
                    block,
                    _writeSemaphore,
                    flush: true,
                    cancellationToken: writeCts.Token).ConfigureAwait(false);

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Sent {Block} on tunnel {TunnelId}", block, Id);
                }
            }
            catch (OperationCanceledException ex) when (!_lifetimeCancellation.IsCancellationRequested)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Tunnel write timed out after {_maxWaitTime}.", ex);
            }
            catch (OperationCanceledException ex)
            {
                throw new TunnelTransportException("Tunnel connection was closed.", ex);
            }
            catch (Exception ex)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
                throw new TunnelTransportException($"Tunnel write failed: {ex.Message}", ex);
            }
        }

        private async Task RunDemuxLoopAsync()
        {
            Exception? fatalError = null;
            try
            {
                var rawStream = _primaryStream!.AsStream();
                while (CanRead)
                {
                    BlockData? maybeBlock = await SharkFrameIO.ReadEncryptedBlockAsync(
                        rawStream,
                        _cipherSession!,
                        SharkDefaults.MaximumBlockLength,
                        _lifetimeCancellation.Token).ConfigureAwait(false);

                    if (maybeBlock is null)
                    {
                        if (Logger.IsEnabled(LogLevel.Information))
                        {
                            Logger.LogInformation("Tunnel {Id} ({Transport}) closed cleanly by peer", Id, TransportName);
                        }
                        break;
                    }

                    var block = maybeBlock.Value;
                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug("Received {Block} on tunnel {TunnelId}", block, Id);
                    }

                    switch (block.Type)
                    {
                        case BlockType.CONNECTED:
                            if (_streams.TryGetValue(block.Id, out var connectedStream))
                            {
                                connectedStream.CompleteConnect(MuxConnectStatus.Connected);
                            }
                            break;

                        case BlockType.CONNECT_FAILED:
                            if (_streams.TryRemove(block.Id, out var failedStream))
                            {
                                _remoteClients.TryRemove(block.Id, out _);
                                var status = block.Data.Length >= 1
                                    ? (MuxConnectStatus)block.Data.Span[0]
                                    : MuxConnectStatus.GeneralFailure;
                                failedStream.CompleteConnect(
                                    status == MuxConnectStatus.Connected ? MuxConnectStatus.GeneralFailure : status);
                            }
                            break;

                        case BlockType.DATA:
                            if (_streams.TryGetValue(block.Id, out var dataStream))
                            {
                                await dataStream.EnqueueInboundDataAsync(block.Data, _lifetimeCancellation.Token).ConfigureAwait(false);
                            }
                            break;

                        case BlockType.HALF_CLOSE:
                            if (_streams.TryGetValue(block.Id, out var halfCloseStream))
                            {
                                halfCloseStream.CompleteInbound();
                            }
                            break;

                        case BlockType.DISCONNECT:
                            HandleRemoteDisconnect(block);
                            break;

                        case BlockType.PING:
                            break;

                        default:
                            throw new SharkException($"Unexpected post-auth block type 0x{block.Type:X2} on tunnel {Id}.");
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (CryptographicException ex)
            {
                fatalError = new TunnelTransportException($"AEAD authentication failed on tunnel {Id}.", ex);
                Logger.LogWarning(ex, "AEAD verification failed on tunnel {Id}; aborting tunnel", Id);
            }
            catch (SharkException ex)
            {
                fatalError = new TunnelTransportException($"Protocol framing error on tunnel {Id}: {ex.Message}", ex);
                Logger.LogWarning(ex, "Protocol framing error on tunnel {Id}; aborting tunnel", Id);
            }
            catch (IOException ex) when (!CanRead)
            {
                fatalError = ex;
            }
            catch (Exception ex)
            {
                fatalError = ex;
                if (CanRead)
                {
                    Logger.LogWarning(ex, "Tunnel {Id} ({Transport}) terminated due to transport error", Id, TransportName);
                }
            }
            finally
            {
                AbortTransport(MuxErrorCodes.NoError);

                foreach (var kvp in _streams)
                {
                    if (_streams.TryRemove(kvp.Key, out var stream))
                    {
                        stream.OnTunnelFaulted(fatalError);
                    }
                }

                _remoteClients.Clear();
                NotifyTunnelClosed();
            }
        }

        private async Task MonitorControlStreamAsync()
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                while (CanRead && _primaryStream is not null)
                {
                    int read = await _primaryStream.ReadAsync(buffer.AsMemory(0, 64), _lifetimeCancellation.Token)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        if (Logger.IsEnabled(LogLevel.Information))
                        {
                            Logger.LogInformation("Tunnel {Id} ({Transport}) control stream closed cleanly by peer", Id, TransportName);
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (CanRead)
                {
                    Logger.LogInformation(ex, "Tunnel {Id} ({Transport}) control stream closed", Id, TransportName);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                AbortTransport(MuxErrorCodes.NoError);
                NotifyTunnelClosed();
            }
        }

        private void HandleRemoteDisconnect(BlockData block)
        {
            if (block.Data.IsEmpty)
            {
                if (block.Id != 0 && _streams.TryRemove(block.Id, out var singleStream))
                {
                    _remoteClients.TryRemove(block.Id, out _);
                    singleStream.OnRemoteDisconnect();
                }
                return;
            }

            List<int>? ids;
            try
            {
                ids = JsonSerializer.Deserialize<List<int>>(block.Data.Span);
            }
            catch (JsonException ex)
            {
                throw new SharkException("Malformed DISCONNECT payload.", ex);
            }

            if (ids is null || ids.Count == 0)
            {
                return;
            }

            foreach (int id in ids)
            {
                _remoteClients.TryRemove(id, out _);
                if (_streams.TryRemove(id, out var stream))
                {
                    stream.OnRemoteDisconnect();
                }
            }
        }

        private async Task RunDisconnectLoopAsync()
        {
            var batch = new List<int>(32);
            var reader = _disconnectChannel.Reader;
            try
            {
                while (await reader.WaitToReadAsync(_lifetimeCancellation.Token).ConfigureAwait(false))
                {
                    batch.Clear();
                    while (batch.Count < 256 && reader.TryRead(out int id))
                    {
                        batch.Add(id);
                    }

                    if (batch.Count == 0 || !CanRead)
                    {
                        continue;
                    }

                    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(batch);
                    var block = new BlockData
                    {
                        Id = 0,
                        Type = BlockType.DISCONNECT,
                        Data = payload
                    };

                    await WriteStreamBlockAsync(block).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (TunnelTransportException)
            {
                AbortTransport(MuxErrorCodes.ProtocolError);
            }
            catch (Exception ex)
            {
                if (CanRead)
                {
                    Logger.LogWarning(ex, "Disconnect writer loop failed on tunnel {Id}", Id);
                }
                AbortTransport(MuxErrorCodes.ProtocolError);
            }
        }

        private async Task RunIdleMonitorAsync()
        {
            int intervalMs = Math.Clamp((int)(_maxWaitTime.TotalMilliseconds / 4), 250, 5000);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            try
            {
                while (await timer.WaitForNextTickAsync(_lifetimeCancellation.Token).ConfigureAwait(false))
                {
                    bool shouldClose = false;
                    lock (_stateLock)
                    {
                        if (!Disposed &&
                            _closing == 0 &&
                            _activeLeases == 0 &&
                            _streams.IsEmpty &&
                            _idleDeadlineTicks != 0 &&
                            Environment.TickCount64 >= _idleDeadlineTicks)
                        {
                            _closing = 1;
                            shouldClose = true;
                        }
                    }

                    if (shouldClose)
                    {
                        if (Logger.IsEnabled(LogLevel.Information))
                        {
                            Logger.LogInformation("Tunnel {Id} ({Transport}) idle for {MaxWaitTime}; closing", Id, TransportName, _maxWaitTime);
                        }
                        AbortTransport(MuxErrorCodes.NoError);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void NotifyTunnelClosed()
        {
            if (Interlocked.Exchange(ref _tunnelClosedNotified, 1) == 0)
            {
                _tunnelClosed?.Invoke(this);
            }
        }

        private void AbortTransport(long errorCode)
        {
            if (Interlocked.Exchange(ref _transportAborted, 1) != 0)
            {
                return;
            }

            Volatile.Write(ref _closing, 1);
            _disconnectChannel.Writer.TryComplete();

            try
            {
                _lifetimeCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            var conn = _connection;
            if (conn is not null)
            {
                _ = CloseConnectionQuietlyAsync(conn, errorCode);
            }
        }

        private static async Task CloseConnectionQuietlyAsync(ITransportConnection connection, long errorCode)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await connection.CloseAsync(errorCode, cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private static async ValueTask DisposeTransportStreamQuietlyAsync(ITransportStream? stream, bool abort)
        {
            if (stream is null)
            {
                return;
            }

            if (abort)
            {
                try
                {
                    stream.Abort();
                }
                catch
                {
                }
            }

            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        public int ChangeId(int id)
        {
            int oldId = Id;
            Id = id;
            return oldId;
        }

        public Task<ISocketClient> ConnectToAsync(
            int _,
            IPAddress address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(address);
            return ConnectToAsync(_, address.ToString(), port, type, cancellationToken);
        }

        public Task<ISocketClient> ConnectToAsync(
            int _,
            string address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(address);

            var targetRemote = new ServerEndpoint
            {
                Address = address,
                Port = checked((ushort)port)
            };

            return ConnectTransportAsync(targetRemote, cancellationToken);
        }

        private async Task<ISocketClient> ConnectTransportAsync(
            ServerEndpoint targetRemote,
            CancellationToken cancellationToken)
        {
            targetRemote.Validate();

            var connectOptions = new ProxyRemoteOptions
            {
                Remote = targetRemote,
                MaxClientCount = _remoteOptions.MaxClientCount,
                Transport = _remoteOptions.Transport,
                ServerName = _remoteOptions.ServerName,
                ServerCertificateSha256 = _remoteOptions.ServerCertificateSha256,
                AllowSelfSignedServerCertificate = _remoteOptions.AllowSelfSignedServerCertificate,
                MaxWaitTimeSeconds = _remoteOptions.MaxWaitTimeSeconds,
                HandshakeTimeoutSeconds = _remoteOptions.HandshakeTimeoutSeconds
            };

            _serverCacheKey = BuildServerCacheKey(targetRemote);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            connectCts.CancelAfter(_connectTimeout);
            try
            {
                _connection = await _transport.ConnectAsync(connectOptions, connectCts.Token).ConfigureAwait(false);
                return this;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !_lifetimeCancellation.IsCancellationRequested)
            {
                AbortTransport(MuxErrorCodes.NoError);
                throw new SharkException(
                    $"Connecting to Shark server {targetRemote.ToString(TransportName)} timed out after {_connectTimeout}.",
                    ex);
            }
            catch (OperationCanceledException ex) when (_lifetimeCancellation.IsCancellationRequested)
            {
                throw new SharkException(
                    $"Connecting to Shark server {targetRemote.ToString(TransportName)} was cancelled.",
                    ex);
            }
            catch
            {
                AbortTransport(MuxErrorCodes.NoError);
                throw;
            }
        }

        public Task<ISocketClient> ConnectToAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endPoint);
            return ConnectToAsync(id, endPoint.Address, endPoint.Port, type, cancellationToken);
        }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_primaryStream is null)
            {
                throw new InvalidOperationException("Tunnel stream is not connected.");
            }
            return _primaryStream.ReadAsync(buffer, cancellationToken);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_primaryStream is null)
            {
                throw new InvalidOperationException("Tunnel stream is not connected.");
            }
            return _primaryStream.WriteAsync(buffer, cancellationToken);
        }

        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            if (_primaryStream is null)
            {
                return Task.CompletedTask;
            }
            return _primaryStream.FlushAsync(cancellationToken).AsTask();
        }

        public void ShutdownSend()
        {
            if (_primaryStream is not null)
            {
                _ = _primaryStream.CompleteWritesAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            AbortTransport(MuxErrorCodes.NoError);
            await AwaitBackgroundTasksAsync().ConfigureAwait(false);
            await DisposeOwnedResourcesAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            AbortTransport(MuxErrorCodes.NoError);
            _ = DisposeAfterTasksAsync();
            GC.SuppressFinalize(this);
        }

        private async Task DisposeAfterTasksAsync()
        {
            await AwaitBackgroundTasksAsync().ConfigureAwait(false);
            await DisposeOwnedResourcesAsync().ConfigureAwait(false);
        }

        private async Task AwaitBackgroundTasksAsync()
        {
            var tasks = new List<Task>(3);
            if (_readLoopTask is not null) tasks.Add(_readLoopTask);
            if (_disconnectLoopTask is not null) tasks.Add(_disconnectLoopTask);
            if (_idleMonitorTask is not null) tasks.Add(_idleMonitorTask);

            if (tasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async ValueTask DisposeOwnedResourcesAsync()
        {
            if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
            {
                return;
            }

            foreach (var kvp in _streams)
            {
                if (_streams.TryRemove(kvp.Key, out var stream))
                {
                    stream.OnTunnelFaulted(null);
                }
            }

            _remoteClients.Clear();

            if (_primaryStream is not null)
            {
                try
                {
                    await _primaryStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
                _primaryStream = null;
            }

            if (_connection is not null)
            {
                try
                {
                    await _connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
                _connection = null;
            }

            _cipherSession?.Dispose();
            _writeSemaphore.Dispose();
            _lifetimeCancellation.Dispose();
            // NOTE: NEVER dispose singleton _authenticator, _keyMaterialDeriver, _transport, or _zeroRttCache!
        }
    }
}
