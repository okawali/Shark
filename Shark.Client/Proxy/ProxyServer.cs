using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Client.Net;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Net.Client;
using Shark.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Proxy
{
    public abstract class ProxyServer : IProxyServer, IAsyncDisposable
    {
        internal const int ScaleOutStreamThreshold = 8;
        internal const int DefaultAutoMaxPoolSize = 4;

        private readonly ConcurrentDictionary<int, IProxyClient> _clients = new();
        private readonly ConcurrentDictionary<int, ISharkClient> _sharks = new();
        private readonly ConcurrentDictionary<ISharkClient, AsyncServiceScope> _sharkScopes = new();
        private readonly CancellationTokenSource _lifetimeCancellation = new();
        private readonly Lock _poolSync = new();

        private TaskCompletionSource<bool> _poolChanged;
        private int _waitingCount;
        private int _pendingWaiters;
        private int _disposeState;

        protected TimeSpan OperationTimeout { get; }
        protected CancellationToken ServerLifetimeToken => _lifetimeCancellation.Token;

        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public abstract ILogger Logger { get; }

        public IDictionary<int, IProxyClient> Clients => _clients;
        public IDictionary<int, ISharkClient> Sharks => _sharks;
        public int MaxCount => ProxyOptions.Value.MaxClientCount;
        internal int EffectiveMaxPoolSize => MaxCount == 0 ? DefaultAutoMaxPoolSize : MaxCount;
        public IOptions<ProxyRemoteOptions> ProxyOptions { get; }
        public ServerEndpoint Remote => ProxyOptions.Value.Remote;
        public IServiceProvider ServiceProvider { get; }

        protected string RemoteDisplay => Remote.ToString(ResolveConfiguredTransportName());

        private string ResolveConfiguredTransportName()
        {
            string? configured = ProxyOptions.Value.Transport;
            return string.IsNullOrWhiteSpace(configured)
                ? SharkDefaults.DefaultTransportName
                : configured.Trim().ToLowerInvariant();
        }

        protected ProxyServer(IServiceProvider serviceProvider, IOptions<ProxyRemoteOptions> options)
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(options);

            ProxyOptions = options;
            ServiceProvider = serviceProvider;
            _poolChanged = CreatePoolSignal();

            int seconds = options.Value.MaxWaitTimeSeconds;
            if (seconds <= 0)
            {
                var configuration = serviceProvider.GetService<IConfiguration>();
                if (!int.TryParse(configuration?["shark:maxWaitTime"] ?? configuration?["client:maxWaitTime"], out seconds) || seconds <= 0)
                {
                    seconds = SharkDefaults.DefaultMaxWaitTime / 1000;
                }
            }

            OperationTimeout = TimeSpan.FromSeconds(seconds);
        }

        protected bool TryRegisterClient(IProxyClient client)
        {
            return _clients.TryAdd(client.Id, client);
        }

        public virtual void RemoveClient(IProxyClient client)
        {
            if (client is null)
            {
                return;
            }

            _clients.TryRemove(client.Id, out _);
        }

        public async Task<ISharkClient> GetOrCreateSharkClient(CancellationToken cancellationToken = default)
        {
            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            waitCancellation.CancelAfter(OperationTimeout);

            while (true)
            {
                waitCancellation.Token.ThrowIfCancellationRequested();

                ITunnelClient? existing = null;
                bool createNew = false;
                Task poolChangedTask;

                lock (_poolSync)
                {
                    existing = FindLeastLoadedHealthyLocked();
                    int totalCapacity = _sharks.Count + _waitingCount;
                    if (existing is null && totalCapacity < EffectiveMaxPoolSize && _waitingCount == 0)
                    {
                        _waitingCount++;
                        createNew = true;
                    }
                    poolChangedTask = _poolChanged.Task;
                }

                if (existing is not null)
                {
                    return existing;
                }

                if (createNew)
                {
                    AsyncServiceScope scope = default;
                    ITunnelClient? tunnel = null;
                    bool published = false;
                    try
                    {
                        scope = ServiceProvider.CreateAsyncScope();
                        tunnel = scope.ServiceProvider.GetRequiredService<ITunnelClient>();
                        if (!_sharkScopes.TryAdd(tunnel, scope))
                        {
                            throw new SharkException("Failed to track shark tunnel service scope.");
                        }

                        tunnel.TunnelClosed += OnTunnelClosed;
                        await tunnel.ConnectAndAuthenticateAsync(Remote, waitCancellation.Token).ConfigureAwait(false);
                        published = PublishShark(tunnel);
                        if (!published)
                        {
                            throw new SharkException("Failed to publish authenticated shark tunnel.");
                        }
                        return tunnel;
                    }
                    catch
                    {
                        if (!published)
                        {
                            ReleasePendingShark();
                        }

                        if (tunnel is not null)
                        {
                            RetireShark(tunnel);
                        }
                        else
                        {
                            await scope.DisposeAsync().ConfigureAwait(false);
                        }
                        throw;
                    }
                }

                await poolChangedTask.WaitAsync(waitCancellation.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Dispatches a new proxy stream to the least-loaded healthy tunnel (scaling up to
        /// <see cref="EffectiveMaxPoolSize"/> when active load exceeds <see cref="ScaleOutStreamThreshold"/>)
        /// with atomic lease acquisition (zero race with idle close) and 0-RTT initial stream piggybacking
        /// whenever a new tunnel connection is created.
        /// </summary>
        internal async Task<(ITunnelClient Tunnel, TunnelOpenResult Result, bool LeaseHeld)> OpenTunnelStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
            waitCancellation.CancelAfter(OperationTimeout);

            while (true)
            {
                waitCancellation.Token.ThrowIfCancellationRequested();

                ITunnelClient? leasedExisting = null;
                bool createNew = false;
                bool retryImmediately = false;
                Task poolChangedTask;

                lock (_poolSync)
                {
                    ITunnelClient? leastLoaded = FindLeastLoadedHealthyLocked();
                    int totalCapacity = _sharks.Count + _waitingCount;
                    bool canGrowPool = totalCapacity < EffectiveMaxPoolSize;

                    if (leastLoaded is null)
                    {
                        if (canGrowPool && (_waitingCount == 0 || Volatile.Read(ref _pendingWaiters) >= ScaleOutStreamThreshold))
                        {
                            _waitingCount++;
                            createNew = true;
                        }
                    }
                    else if (leastLoaded.ActiveStreamCount >= ScaleOutStreamThreshold && canGrowPool)
                    {
                        _waitingCount++;
                        createNew = true;
                    }
                    else if (leastLoaded.TryAcquireLease())
                    {
                        leasedExisting = leastLoaded;
                    }
                    else
                    {
                        // Candidate just transitioned into closing state; prune and re-evaluate immediately.
                        if (_sharks.TryGetValue(leastLoaded.Id, out var current) && ReferenceEquals(current, leastLoaded))
                        {
                            _sharks.TryRemove(leastLoaded.Id, out _);
                        }
                        retryImmediately = true;
                    }

                    poolChangedTask = _poolChanged.Task;
                }

                if (retryImmediately)
                {
                    continue;
                }

                if (leasedExisting is not null)
                {
                    try
                    {
                        var openResult = await leasedExisting.OpenStreamAsync(streamId, target, connectTimeout, cancellationToken)
                            .ConfigureAwait(false);
                        return (leasedExisting, openResult, true);
                    }
                    catch (TunnelTransportException)
                    {
                        leasedExisting.ReleaseLease();
                        RetireShark(leasedExisting);
                        throw;
                    }
                    catch
                    {
                        leasedExisting.ReleaseLease();
                        throw;
                    }
                }

                if (createNew)
                {
                    AsyncServiceScope scope = default;
                    ITunnelClient? tunnel = null;
                    bool published = false;
                    bool waitingReleased = false;
                    bool leaseHeld = false;

                    try
                    {
                        Logger.LogDebug("Creating new shark tunnel connection to {Remote}", RemoteDisplay);
                        scope = ServiceProvider.CreateAsyncScope();
                        tunnel = scope.ServiceProvider.GetRequiredService<ITunnelClient>();
                        if (!_sharkScopes.TryAdd(tunnel, scope))
                        {
                            throw new SharkException("Failed to track shark tunnel service scope.");
                        }

                        tunnel.TunnelClosed += OnTunnelClosed;

                        var openResult = await tunnel.ConnectAndOpenFirstStreamAsync(
                            Remote,
                            streamId,
                            target,
                            connectTimeout,
                            onAuthenticated: t =>
                            {
                                waitingReleased = true;
                                if (t.TryAcquireLease())
                                {
                                    leaseHeld = true;
                                    published = PublishShark(t);
                                    if (!published)
                                    {
                                        t.ReleaseLease();
                                        leaseHeld = false;
                                    }
                                }
                                else
                                {
                                    ReleasePendingShark();
                                }
                            },
                            cancellationToken: waitCancellation.Token).ConfigureAwait(false);

                        if (!published)
                        {
                            if (openResult.Stream is not null)
                            {
                                await openResult.Stream.DisposeAsync().ConfigureAwait(false);
                            }
                            throw new TunnelTransportException("Failed to publish authenticated shark tunnel.");
                        }

                        return (tunnel, openResult, leaseHeld);
                    }
                    catch (Exception ex)
                    {
                        if (leaseHeld && tunnel is not null)
                        {
                            tunnel.ReleaseLease();
                        }

                        if (!waitingReleased)
                        {
                            ReleasePendingShark();
                        }

                        if (tunnel is not null)
                        {
                            RetireShark(tunnel);
                        }
                        else
                        {
                            await scope.DisposeAsync().ConfigureAwait(false);
                        }

                        string remoteEndpoint = Remote.ToString(tunnel?.TransportName ?? ResolveConfiguredTransportName());
                        if (ex is OperationCanceledException &&
                            !cancellationToken.IsCancellationRequested &&
                            !_lifetimeCancellation.IsCancellationRequested)
                        {
                            throw new SharkException($"Timed out connecting to remote shark server {remoteEndpoint}.", ex);
                        }

                        Logger.LogWarning(ex, "Connect to remote shark server {Remote} failed", remoteEndpoint);
                        throw;
                    }
                }

                Interlocked.Increment(ref _pendingWaiters);
                try
                {
                    await poolChangedTask.WaitAsync(waitCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (
                    !cancellationToken.IsCancellationRequested &&
                    !_lifetimeCancellation.IsCancellationRequested)
                {
                    throw new SharkException($"Timed out waiting for an available shark connection to {RemoteDisplay}.", ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingWaiters);
                }
            }
        }

        private ITunnelClient? FindLeastLoadedHealthyLocked()
        {
            ITunnelClient? best = null;
            int minStreams = int.MaxValue;

            foreach (var candidate in _sharks.Values)
            {
                if (candidate is ITunnelClient tunnel && tunnel.IsHealthy)
                {
                    int load = tunnel.ActiveStreamCount;
                    if (load < minStreams)
                    {
                        minStreams = load;
                        best = tunnel;
                    }
                }
            }

            return best;
        }

        private void OnTunnelClosed(ITunnelClient tunnel)
        {
            RetireShark(tunnel);
        }

        protected bool PublishShark(ISharkClient shark)
        {
            bool added = false;
            lock (_poolSync)
            {
                if (_waitingCount > 0)
                {
                    _waitingCount--;
                }

                if (!Disposed && shark is not null && shark.Initialized && shark.CanRead && !shark.Disposed)
                {
                    added = _sharks.TryAdd(shark.Id, shark);
                }
            }

            SignalPoolChanged();

            if (!added && shark is not null)
            {
                RetireShark(shark);
            }

            return added;
        }

        protected void RetireShark(ISharkClient? shark)
        {
            if (shark is null)
            {
                return;
            }

            if (shark is ITunnelClient tunnel)
            {
                tunnel.TunnelClosed -= OnTunnelClosed;
            }

            lock (_poolSync)
            {
                if (_sharks.TryGetValue(shark.Id, out var current) && ReferenceEquals(current, shark))
                {
                    _sharks.TryRemove(shark.Id, out _);
                }
            }

            _ = DisposeSharkAsync(shark);
            SignalPoolChanged();
        }

        private void ReleasePendingShark()
        {
            lock (_poolSync)
            {
                if (_waitingCount > 0)
                {
                    _waitingCount--;
                }
            }

            SignalPoolChanged();
        }

        private async Task DisposeSharkAsync(ISharkClient shark)
        {
            try
            {
                if (_sharkScopes.TryRemove(shark, out var scope))
                {
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
                else if (shark is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    shark.Dispose();
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to dispose shark tunnel {Id}", shark.Id);
            }
        }

        private void SignalPoolChanged()
        {
            TaskCompletionSource<bool> signal;
            lock (_poolSync)
            {
                signal = _poolChanged;
                _poolChanged = CreatePoolSignal();
            }

            signal.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> CreatePoolSignal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public abstract Task Start(CancellationToken token);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            _lifetimeCancellation.Cancel();
            SignalPoolChanged();

            foreach (var clientPair in _clients)
            {
                if (_clients.TryRemove(clientPair.Key, out var client))
                {
                    try
                    {
                        client.Dispose();
                    }
                    catch
                    {
                    }
                }
            }

            var disposeTasks = new List<Task>();
            foreach (var sharkPair in _sharks)
            {
                if (_sharks.TryRemove(sharkPair.Key, out var shark))
                {
                    if (shark is ITunnelClient tunnel)
                    {
                        tunnel.TunnelClosed -= OnTunnelClosed;
                    }
                    disposeTasks.Add(DisposeSharkAsync(shark));
                }
            }

            foreach (var shark in _sharkScopes.Keys)
            {
                disposeTasks.Add(DisposeSharkAsync(shark));
            }

            if (disposeTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(disposeTasks).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            lock (_poolSync)
            {
                _waitingCount = 0;
            }

            _lifetimeCancellation.Dispose();
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            if (disposing)
            {
                _lifetimeCancellation.Cancel();
                SignalPoolChanged();

                foreach (var clientPair in _clients)
                {
                    if (_clients.TryRemove(clientPair.Key, out var client))
                    {
                        try
                        {
                            client.Dispose();
                        }
                        catch
                        {
                        }
                    }
                }

                foreach (var sharkPair in _sharks)
                {
                    if (_sharks.TryRemove(sharkPair.Key, out var shark))
                    {
                        if (shark is ITunnelClient tunnel)
                        {
                            tunnel.TunnelClosed -= OnTunnelClosed;
                        }
                        _ = DisposeSharkAsync(shark);
                    }
                }

                foreach (var shark in _sharkScopes.Keys)
                {
                    _ = DisposeSharkAsync(shark);
                }

                lock (_poolSync)
                {
                    _waitingCount = 0;
                }

                _lifetimeCancellation.Dispose();
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}
