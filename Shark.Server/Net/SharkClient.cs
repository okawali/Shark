using Microsoft.Extensions.Logging;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Net.Server;
using Shark.Options;
using Shark.Security.Authentication;
using Shark.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Shark.Server.Net
{
    public abstract class SharkClient : ISharkClient
    {
        private readonly ConcurrentDictionary<int, ISocketClient> _remoteClients = new();
        private readonly ConcurrentDictionary<int, Task> _operations = new();
        private readonly Channel<int> _disconnectChannel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        private readonly Timer _authenticationTimer;
        private readonly CancellationTokenSource _lifetimeCancellation;
        private int _authenticated;
        private int _disposeState;
        private int _nextOperationId;
        private int _transportAborted;
        private long _closeErrorCode = MuxErrorCodes.NoError;

        public int Id { get; private set; }
        public ISharkServer Server { get; }
        public IDictionary<int, ISocketClient> RemoteClients => _remoteClients;
        public abstract string TransportName { get; }
        public bool CanRead => !Disposed && !_lifetimeCancellation.IsCancellationRequested;
        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public bool Initialized => Volatile.Read(ref _authenticated) != 0;

        public abstract ILogger Logger { get; }
        public abstract IServiceProvider ServiceProvider { get; }
        protected abstract IAuthenticator Authenticator { get; }
        protected virtual bool UseBlockFraming => true;

        protected CancellationToken LifetimeToken => _lifetimeCancellation.Token;
        internal CancellationToken InternalLifetimeToken => _lifetimeCancellation.Token;
        protected TimeSpan OperationTimeout { get; }
        protected TimeSpan HandshakeTimeout { get; }
        protected TimeSpan ConnectTimeout { get; }
        internal TimeSpan InternalOperationTimeout => OperationTimeout;
        internal TimeSpan InternalConnectTimeout => ConnectTimeout;
        protected long CloseErrorCode => Volatile.Read(ref _closeErrorCode);

        public abstract event Action<ISocketClient>? RemoteDisconnected;

        protected SharkClient(
            SharkServer server,
            BindingOptions? bindingOptions,
            CancellationToken lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(server);

            var options = bindingOptions ?? new BindingOptions();
            Id = RandomIdGenerator.NewId();
            Server = server;
            OperationTimeout = TimeSpan.FromSeconds(Math.Max(1, options.MaxWaitTimeSeconds));
            HandshakeTimeout = TimeSpan.FromSeconds(Math.Max(1, options.HandshakeTimeoutSeconds));
            ConnectTimeout = TimeSpan.FromSeconds(Math.Max(1, options.ConnectTimeoutSeconds));
            _lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            _authenticationTimer = new Timer(
                OnAuthenticationTimeout,
                null,
                HandshakeTimeout,
                Timeout.InfiniteTimeSpan);
        }

        internal void SetUnregisteredId(int id)
        {
            if (id <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(id), "Client ID must be strictly positive.");
            }

            Id = id;
        }

        protected void SetCloseErrorCode(long errorCode)
        {
            Interlocked.CompareExchange(ref _closeErrorCode, errorCode, MuxErrorCodes.NoError);
        }

        internal void RequestServerShutdown()
        {
            SetCloseErrorCode(MuxErrorCodes.ServerShutdown);
            AbortConnection();
        }

        protected int SelectNegotiatedSessionId(int requestedId)
        {
            // Read-only pre-authentication check: NEVER mutates SharkServer.Clients before mutual auth completes!
            if (requestedId <= 0 || requestedId == Id)
            {
                return Id;
            }

            if (Server is SharkServer sharkServer && !sharkServer.IsClientIdInUse(requestedId, this))
            {
                return requestedId;
            }

            return Id;
        }

        public int ChangeId(int id)
        {
            if (id <= 0)
            {
                throw new SharkException($"Client id must be strictly positive (got {id}).");
            }

            var oldId = Id;
            if (id == oldId)
            {
                return oldId;
            }

            if (Server is not SharkServer sharkServer || !sharkServer.TryChangeClientId(this, oldId, id))
            {
                throw new SharkException($"Cannot change shark client id from {oldId} to {id}");
            }

            Id = id;
            return oldId;
        }

        protected void MarkAuthenticated()
        {
            if (Interlocked.Exchange(ref _authenticated, 1) != 0)
            {
                return;
            }

            try
            {
                _authenticationTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }

            if (UseBlockFraming && CanRead)
            {
                TrackOperation(RunDisconnectWriterAsync());
            }
        }

        private async Task RunDisconnectWriterAsync()
        {
            var ids = new List<int>(64);
            try
            {
                var reader = _disconnectChannel.Reader;
                while (await reader.WaitToReadAsync(LifetimeToken).ConfigureAwait(false))
                {
                    ids.Clear();
                    while (ids.Count < 256 && reader.TryRead(out var id))
                    {
                        ids.Add(id);
                    }

                    if (ids.Count > 0 && CanRead)
                    {
                        await SendDisconnectAsync(ids, LifetimeToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (CanRead)
                {
                    Logger.LogWarning(ex, "Failed to send disconnect notification; retiring shark client {Id}", Id);
                    AbortConnection();
                }
            }
        }

        private async Task SendDisconnectAsync(List<int> ids, CancellationToken cancellationToken)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(ids);
            var block = new BlockData
            {
                Id = 0,
                Type = BlockType.DISCONNECT,
                Data = payload
            };

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Send DISCONNECT for {Count} stream(s) on client {Id}", ids.Count, Id);
            }

            await WriteBlockAsync(block, cancellationToken).ConfigureAwait(false);
        }

        public void RemoveRemoteClient(int id)
        {
            bool removed = _remoteClients.TryRemove(id, out _);
            if (removed && UseBlockFraming && Initialized && CanRead)
            {
                _disconnectChannel.Writer.TryWrite(id);
            }
        }

        internal bool TryRemoveRemoteClientSilent(int id, out ISocketClient? removed)
        {
            return _remoteClients.TryRemove(id, out removed);
        }

        internal void EnqueueDisconnectNotification(int id)
        {
            if (UseBlockFraming && Initialized && CanRead)
            {
                _disconnectChannel.Writer.TryWrite(id);
            }
        }

        protected bool TryAddRemoteClient(ISocketClient client)
        {
            return client is not null && _remoteClients.TryAdd(client.Id, client);
        }

        public virtual Task<ISocketClient> ConnectToAsync(
            int id,
            IPAddress address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(address);
            return ConnectToAsync(id, new IPEndPoint(address, port), type, cancellationToken);
        }

        public virtual async Task<ISocketClient> ConnectToAsync(
            int id,
            string address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            if (port < 0 || port > ushort.MaxValue)
            {
                throw new SharkException($"Target port {port} is out of valid range.");
            }

            var target = new HostData
            {
                Address = address ?? string.Empty,
                Port = (ushort)port,
                Type = type
            };
            target.Validate();

            using var linkedCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? LifetimeToken;

            return await ConnectToHostCoreAsync(id, target, effectiveToken).ConfigureAwait(false);
        }

        public virtual async Task<ISocketClient> ConnectToAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endPoint);
            if (type == RemoteType.Tcp && (endPoint.Port <= 0 || endPoint.Port > ushort.MaxValue))
            {
                throw new SharkException($"Target TCP port {endPoint.Port} must be between 1 and 65535.");
            }

            using var linkedCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, cancellationToken)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? LifetimeToken;

            return await ConnectToEndPointCoreAsync(id, endPoint, type, effectiveToken).ConfigureAwait(false);
        }

        protected abstract Task<ISocketClient> ConnectToHostCoreAsync(
            int id,
            HostData target,
            CancellationToken cancellationToken);

        protected abstract Task<ISocketClient> ConnectToEndPointCoreAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type,
            CancellationToken cancellationToken);

        public abstract Task AuthAsync(CancellationToken cancellationToken = default);
        public abstract Task<BlockData?> ReadBlockAsync(CancellationToken cancellationToken = default);
        public abstract Task WriteBlockAsync(BlockData block, CancellationToken cancellationToken = default);

        public virtual Task<BlockData> FastConnectAsync(
            int id,
            HostData hostData,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Shark.Server does not initiate outbound FastConnectAsync requests.");
        }

        public virtual Task ProxyToAsync(int id, HostData hostData, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Shark.Server does not initiate outbound ProxyToAsync requests.");
        }

        public virtual Task SendHalfCloseAsync(int id, CancellationToken cancellationToken = default)
        {
            var block = new BlockData
            {
                Id = id,
                Type = BlockType.HALF_CLOSE
            };
            return WriteBlockAsync(block, cancellationToken);
        }

        private void OnAuthenticationTimeout(object? state)
        {
            if (Initialized || Disposed)
            {
                return;
            }

            Logger.LogWarning(
                "Shark authentication did not complete within {Timeout} for {Id}",
                HandshakeTimeout,
                Id);
            SetCloseErrorCode(MuxErrorCodes.AuthFailed);
            AbortConnection();
        }

        internal virtual void AbortConnection()
        {
            if (Interlocked.Exchange(ref _transportAborted, 1) != 0)
            {
                return;
            }

            _disconnectChannel.Writer.TryComplete();
            try
            {
                _lifetimeCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal virtual ValueTask CloseTransportAsync() => ValueTask.CompletedTask;

        internal void TrackOperation(Task operation)
        {
            if (operation is null)
            {
                return;
            }

            var operationId = Interlocked.Increment(ref _nextOperationId);
            _operations.TryAdd(operationId, operation);
            _ = ObserveOperation(operationId, operation);
        }

        private async Task ObserveOperation(int operationId, Task operation)
        {
            try
            {
                await operation.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!CanRead)
            {
            }
            catch (Exception ex)
            {
                if (CanRead)
                {
                    Logger.LogError(ex, "Shark operation {OperationId} failed on client {Id}", operationId, Id);
                }
            }
            finally
            {
                _operations.TryRemove(operationId, out _);
            }
        }

        internal async Task DrainOperationsAsync()
        {
            while (true)
            {
                var activeOperations = _operations.Values.ToArray();
                if (activeOperations.Length == 0)
                {
                    return;
                }

                try
                {
                    await Task.WhenAll(activeOperations).WaitAsync(OperationTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Logger.LogWarning(
                        "Timed out waiting for {Count} shark operations to finish on client {Id}",
                        activeOperations.Length,
                        Id);
                    return;
                }
                catch (Exception)
                {
                }
            }
        }

        #region IDisposable Support
        protected virtual void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            if (disposing)
            {
                AbortConnection();
                _authenticationTimer.Dispose();

                foreach (var remoteClient in _remoteClients.Values.ToArray())
                {
                    try
                    {
                        remoteClient.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Failed to dispose remote client {Id}", remoteClient.Id);
                    }
                }
                _remoteClients.Clear();

                // NEVER dispose singleton Authenticator or IKeyMaterialDeriver here!
                _lifetimeCancellation.Dispose();
                Server.RemoveClient(this);
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
        #endregion

        public abstract ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        public abstract ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
        public abstract Task FlushAsync(CancellationToken cancellationToken = default);
    }
}
