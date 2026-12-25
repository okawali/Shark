using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shark.Net;
using Shark.Net.Server;
using Shark.Options;
using Shark.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net
{
    public abstract class SharkServer : ISharkServer
    {
        private readonly record struct ClientRegistration(IServiceScope Scope, bool HoldsConnectionSlot);

        private readonly ConcurrentDictionary<int, ISharkClient> _clients = new();
        private readonly ConcurrentDictionary<ISharkClient, ClientRegistration> _clientRegistrations = new();
        private readonly Lock _clientIdentitySync = new();
        private readonly SemaphoreSlim? _connectionSlots;
        private int _disposeState;

        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public IDictionary<int, ISharkClient> Clients => _clients;

        protected BindingOptions BindingOptions { get; }
        public abstract ILogger Logger { get; }
        public abstract IServiceProvider ServiceProvider { get; }

        public event Action<ISharkClient>? OnConnected;

        protected SharkServer(BindingOptions? bindingOptions = null)
        {
            BindingOptions = bindingOptions ?? new BindingOptions();
            if (BindingOptions.MaxConnections > 0)
            {
                _connectionSlots = new SemaphoreSlim(BindingOptions.MaxConnections, BindingOptions.MaxConnections);
            }
        }

        public ISharkServer OnClientConnected(Action<ISharkClient> onConnected)
        {
            OnConnected += onConnected;
            return this;
        }

        protected async ValueTask<bool> AcquireConnectionSlotAsync(CancellationToken token)
        {
            if (_connectionSlots is null)
            {
                return false;
            }

            await _connectionSlots.WaitAsync(token).ConfigureAwait(false);
            return true;
        }

        protected void ReleaseConnectionSlot()
        {
            if (_connectionSlots is null)
            {
                return;
            }

            try
            {
                _connectionSlots.Release();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SemaphoreFullException)
            {
            }
        }

        internal bool IsClientIdInUse(int id, ISharkClient? excludeClient = null)
        {
            if (id <= 0)
            {
                return true;
            }

            return _clients.TryGetValue(id, out var existing) && !ReferenceEquals(existing, excludeClient);
        }

        public void RemoveClient(int id)
        {
            ISharkClient? client = null;
            ClientRegistration registration = default;
            bool hasRegistration = false;

            lock (_clientIdentitySync)
            {
                if (_clients.TryRemove(id, out client) && client is not null)
                {
                    hasRegistration = _clientRegistrations.TryRemove(client, out registration);
                }
            }

            if (hasRegistration)
            {
                CompleteClientRegistrationCleanup(registration, client?.Id ?? id);
            }
        }

        public void RemoveClient(ISharkClient client)
        {
            if (client is null)
            {
                return;
            }

            ClientRegistration registration = default;
            bool hasRegistration;

            lock (_clientIdentitySync)
            {
                if (_clients.TryGetValue(client.Id, out var current) && ReferenceEquals(current, client))
                {
                    _clients.TryRemove(client.Id, out _);
                }
                else
                {
                    foreach (var pair in _clients)
                    {
                        if (ReferenceEquals(pair.Value, client))
                        {
                            _clients.TryRemove(pair.Key, out _);
                            break;
                        }
                    }
                }

                hasRegistration = _clientRegistrations.TryRemove(client, out registration);
            }

            if (hasRegistration)
            {
                CompleteClientRegistrationCleanup(registration, client.Id);
            }
        }

        internal bool TryChangeClientId(ISharkClient client, int oldId, int newId)
        {
            if (client is null || newId <= 0)
            {
                return false;
            }

            lock (_clientIdentitySync)
            {
                if (Disposed)
                {
                    return false;
                }

                if (oldId == newId)
                {
                    return _clients.TryGetValue(oldId, out var current) && ReferenceEquals(current, client);
                }

                if (_clients.TryGetValue(newId, out var existing) && !ReferenceEquals(existing, client))
                {
                    return false;
                }

                if (!_clients.TryGetValue(oldId, out var oldClient) || !ReferenceEquals(oldClient, client))
                {
                    return false;
                }

                _clients.TryRemove(oldId, out _);
                if (_clients.TryAdd(newId, client))
                {
                    return true;
                }

                _clients.TryAdd(oldId, client);
                return false;
            }
        }

        protected void OnClientConnect(SharkClient client, IServiceScope scope, bool holdsConnectionSlot = false)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(scope);

            lock (_clientIdentitySync)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);

                int candidateId = client.Id;
                while (candidateId <= 0 || !_clients.TryAdd(candidateId, client))
                {
                    candidateId = RandomIdGenerator.NewId();
                    client.SetUnregisteredId(candidateId);
                }

                if (!_clientRegistrations.TryAdd(client, new ClientRegistration(scope, holdsConnectionSlot)))
                {
                    _clients.TryRemove(client.Id, out _);
                    throw new SharkException($"Failed to track service scope for shark client {client.Id}");
                }
            }

            try
            {
                OnConnected?.Invoke(client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private void CompleteClientRegistrationCleanup(ClientRegistration registration, int clientId)
        {
            if (registration.HoldsConnectionSlot)
            {
                ReleaseConnectionSlot();
            }

            DisposeScope(registration.Scope, clientId);
        }

        private void DisposeScope(IServiceScope? scope, int clientId)
        {
            if (scope is null)
            {
                return;
            }

            try
            {
                scope.Dispose();
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to dispose service scope for shark client {Id}", clientId);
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
                foreach (var client in _clients.Values.ToArray())
                {
                    try
                    {
                        client.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Failed to dispose shark client {Id}", client.Id);
                    }
                }
                _clients.Clear();

                foreach (var pair in _clientRegistrations.ToArray())
                {
                    if (_clientRegistrations.TryRemove(pair.Key, out var registration))
                    {
                        CompleteClientRegistrationCleanup(registration, pair.Key.Id);
                    }
                }

                _connectionSlots?.Dispose();
                OnConnected = null;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
        #endregion

        public abstract Task Start(CancellationToken token);
    }
}
