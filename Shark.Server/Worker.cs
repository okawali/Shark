using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.DependencyInjection.Extensions;
using Shark.Net;
using Shark.Net.Server;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Server.Net.Internal;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server
{
    internal sealed class Worker(IServiceProvider services) : BackgroundService
    {
        private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
        private readonly IServiceProvider _services = services;
        private int _nextClientTaskId;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Fail closed on startup if any configured transport/auth/keygen/cipher plugin is missing or misconfigured.
            ValidateConfiguredPlugins();

            var server = _services.GetRequiredService<ISharkServer>();
            server.OnClientConnected(TrackClient);

            try
            {
                await server.Start(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                foreach (var client in server.Clients.Values.OfType<Net.SharkClient>().ToArray())
                {
                    client.RequestServerShutdown();
                }

                await DrainClientTasksAsync().ConfigureAwait(false);

                if (server is IAsyncDisposable asyncServer)
                {
                    await asyncServer.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    server.Dispose();
                }
            }
        }

        private void ValidateConfiguredPlugins()
        {
            using var scope = _services.CreateScope();
            var sp = scope.ServiceProvider;
            var binding = sp.GetRequiredService<IOptions<BindingOptions>>().Value;
            binding.Validate();

            _ = sp.GetByName<ITransport>(binding.Transport);
            _ = sp.GetByConfiguration<IAuthenticator>();
            _ = sp.GetByConfiguration<IKeyMaterialDeriver>();
            using var cipher = sp.GetByConfiguration<ISymmetricCipher>();
        }

        private void TrackClient(ISharkClient client)
        {
            var taskId = Interlocked.Increment(ref _nextClientTaskId);
            var task = HandleClientAsync(client);
            _clientTasks.TryAdd(taskId, task);
            _ = ObserveClientTaskAsync(taskId, client, task);
        }

        private static async Task HandleClientAsync(ISharkClient client)
        {
            await Task.Yield();
            try
            {
                await client.AuthAsync().ConfigureAwait(false);
                if (client is MuxSharkClient muxClient)
                {
                    await muxClient.RunAcceptStreamLoopAsync().ConfigureAwait(false);
                }
                else
                {
                    await client.RunSharkLoop().ConfigureAwait(false);
                }
            }
            catch (AuthenticationException ex)
            {
                client.Logger.LogWarning("Shark client {Id} failed authentication: {Message}", client.Id, ex.Message);
            }
            catch (OperationCanceledException) when (!client.CanRead)
            {
            }
            catch (Exception ex)
            {
                if (client.CanRead)
                {
                    client.Logger.LogError(ex, "Shark client {Id} errored", client.Id);
                }
            }
            finally
            {
                if (client is Net.SharkClient serverClient)
                {
                    serverClient.AbortConnection();
                    await serverClient.DrainOperationsAsync().ConfigureAwait(false);
                    await serverClient.CloseTransportAsync().ConfigureAwait(false);
                }
                client.Dispose();
            }
        }

        private async Task ObserveClientTaskAsync(int taskId, ISharkClient client, Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                client.Logger.LogError(ex, "Unexpected shark client task failure");
            }
            finally
            {
                _clientTasks.TryRemove(taskId, out _);
            }
        }

        private async Task DrainClientTasksAsync()
        {
            while (true)
            {
                var activeTasks = _clientTasks.Values.ToArray();
                if (activeTasks.Length == 0)
                {
                    return;
                }

                try
                {
                    await Task.WhenAll(activeTasks).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
