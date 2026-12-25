using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Client.Net;
using Shark.Constants;
using Shark.Data;
using Shark.DependencyInjection.Extensions;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Proxy
{
    internal abstract class BaseSocketProxyServer : ProxyServer
    {
        private readonly ConcurrentDictionary<int, Task> _clientLoops = new();
        private readonly TaskCompletionSource<IPEndPoint> _listeningTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IReadOnlyList<BoundProxyEndpoint>> _listeningEndpointsTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(TcpListener Listener, ProxyProtocol Protocol)> _listeners = [];
        private IReadOnlyList<BoundProxyEndpoint> _boundEndpoints = [];
        private SemaphoreSlim? _connectionLimiter;
        private int _nextClientLoopId;
        private int _nextStreamId;

        public ProxyProtocol Protocol => ConfiguredEndpoints[0].Protocol;
        public IOptions<BindingOptions> BindingOptions { get; }
        public IReadOnlyList<ProxyEndpointRegistration> ConfiguredEndpoints { get; }
        public IReadOnlyList<BoundProxyEndpoint> BoundEndpoints => _boundEndpoints;
        public IPEndPoint? LocalEndPoint => _boundEndpoints.Count > 0 ? _boundEndpoints[0].EndPoint : null;
        public Task<IPEndPoint> ListeningTask => _listeningTcs.Task;
        public Task<IReadOnlyList<BoundProxyEndpoint>> ListeningEndpointsTask => _listeningEndpointsTcs.Task;

        protected BaseSocketProxyServer(
            ProxyProtocol protocol,
            IServiceProvider serviceProvider,
            IOptions<BindingOptions> bindingOptions,
            IOptions<ProxyRemoteOptions> proxyOptions)
            : this(
                [new ProxyEndpointRegistration { EndPoint = bindingOptions.Value.EndPoint, Protocol = protocol }],
                serviceProvider,
                bindingOptions,
                proxyOptions)
        {
        }

        protected BaseSocketProxyServer(
            IReadOnlyList<ProxyEndpointRegistration> endpoints,
            IServiceProvider serviceProvider,
            IOptions<BindingOptions> bindingOptions,
            IOptions<ProxyRemoteOptions> proxyOptions) : base(serviceProvider, proxyOptions)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentNullException.ThrowIfNull(bindingOptions);

            if (endpoints.Count == 0)
            {
                throw new InvalidOperationException("At least one proxy endpoint must be configured.");
            }

            var validation = new ProxyEndpointsOptions { Endpoints = [.. endpoints] };
            validation.Validate();

            ConfiguredEndpoints = [.. endpoints];
            BindingOptions = bindingOptions;
        }

        public override Task Start(CancellationToken token)
        {
            // Fail closed on startup if the configured ITransport plugin (e.g. "quic") is not installed/registered.
            var transport = ServiceProvider.GetByName<ITransport>(ProxyOptions.Value.Transport);

            int maxConnections = BindingOptions.Value.MaxConnections;
            if (maxConnections > 0)
            {
                _connectionLimiter = new SemaphoreSlim(maxConnections, maxConnections);
            }

            var bound = new List<BoundProxyEndpoint>(ConfiguredEndpoints.Count);
            try
            {
                foreach (var endpoint in ConfiguredEndpoints)
                {
                    var listener = new TcpListener(endpoint.EndPoint);
                    if (endpoint.EndPoint.Address.Equals(IPAddress.IPv6Any))
                    {
                        listener.Server.DualMode = true;
                    }
                    listener.Server.NoDelay = true;
                    listener.Start(BindingOptions.Value.Backlog);

                    _listeners.Add((listener, endpoint.Protocol));
                    bound.Add(new BoundProxyEndpoint((IPEndPoint)listener.LocalEndpoint, endpoint.Protocol));
                }
            }
            catch
            {
                StopAllListenersQuietly();
                _connectionLimiter?.Dispose();
                _connectionLimiter = null;
                throw;
            }

            _boundEndpoints = bound.AsReadOnly();
            _listeningEndpointsTcs.TrySetResult(_boundEndpoints);
            _listeningTcs.TrySetResult(_boundEndpoints[0].EndPoint);

            if (Logger.IsEnabled(LogLevel.Information))
            {
                foreach (var item in _boundEndpoints)
                {
                    Logger.LogInformation(
                        "Started, listening on {Endpoint}, protocol: {Protocol}, transport: {Transport}, max pool: {Max}, backlog: {Backlog}",
                        item.EndPoint,
                        item.Protocol,
                        transport.Name,
                        MaxCount == 0 ? $"auto(1..{DefaultAutoMaxPoolSize})" : MaxCount.ToString(),
                        BindingOptions.Value.Backlog);
                }

                Logger.LogInformation("Shark server {Remote}", Remote.ToString(transport.Name));
            }

            return StartAcceptAllAsync(token);
        }

        private async Task StartAcceptAllAsync(CancellationToken token)
        {
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(token, ServerLifetimeToken);
            var acceptToken = shutdownCts.Token;

            try
            {
                var acceptTasks = new Task[_listeners.Count];
                for (int i = 0; i < _listeners.Count; i++)
                {
                    var (listener, protocol) = _listeners[i];
                    acceptTasks[i] = AcceptEndpointLoopAsync(listener, protocol, acceptToken);
                }

                await Task.WhenAll(acceptTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (acceptToken.IsCancellationRequested)
            {
            }
            finally
            {
                StopAllListenersQuietly();

                var activeLoops = _clientLoops.Values.ToArray();
                if (activeLoops.Length > 0)
                {
                    try
                    {
                        await Task.WhenAll(activeLoops).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        Logger.LogWarning("Timed out waiting for {Count} active proxy sessions to drain during shutdown", activeLoops.Length);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "One or more proxy client loops failed during shutdown");
                    }
                }

                _connectionLimiter?.Dispose();
                _connectionLimiter = null;
            }
        }

        private async Task AcceptEndpointLoopAsync(TcpListener listener, ProxyProtocol protocol, CancellationToken acceptToken)
        {
            try
            {
                while (!acceptToken.IsCancellationRequested)
                {
                    if (_connectionLimiter is not null)
                    {
                        await _connectionLimiter.WaitAsync(acceptToken).ConfigureAwait(false);
                    }

                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(acceptToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        _connectionLimiter?.Release();
                        throw;
                    }

                    client.NoDelay = true;
                    TrackClientLoop(client, protocol, acceptToken);
                }
            }
            catch (OperationCanceledException) when (acceptToken.IsCancellationRequested)
            {
            }
        }

        private void StopAllListenersQuietly()
        {
            foreach (var (listener, _) in _listeners)
            {
                try
                {
                    listener.Stop();
                }
                catch
                {
                }
            }

            _listeners.Clear();
        }

        private void TrackClientLoop(TcpClient client, ProxyProtocol protocol, CancellationToken token)
        {
            int loopId = Interlocked.Increment(ref _nextClientLoopId);
            Task task = StartClientLoopAsync(client, protocol, token);
            _clientLoops.TryAdd(loopId, task);
            _ = ObserveClientLoopAsync(loopId, task);
        }

        private async Task ObserveClientLoopAsync(int loopId, Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Unexpected proxy client loop failure");
            }
            finally
            {
                _clientLoops.TryRemove(loopId, out _);
                try
                {
                    _connectionLimiter?.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task StartClientLoopAsync(TcpClient client, ProxyProtocol protocol, CancellationToken token)
        {
            await Task.Yield();

            ProxyClient? proxyClient = null;
            ITunnelClient? tunnel = null;
            bool leaseHeld = false;

            try
            {
                token.ThrowIfCancellationRequested();

                int streamId = RandomIdGenerator.NextStreamId(ref _nextStreamId);
                proxyClient = CreateClient(streamId, client, protocol);
                TryRegisterClient(proxyClient);

                // Parse local SOCKS5/HTTP/Mixed request BEFORE acquiring any tunnel lease so invalid/slowloris
                // clients never consume upstream tunnel capacity.
                HostData target;
                using (var requestCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    requestCts.CancelAfter(OperationTimeout);
                    target = await proxyClient.StartAndProcessRequest(requestCts.Token).ConfigureAwait(false);
                }

                TunnelOpenResult openResult;
                try
                {
                    (tunnel, openResult, leaseHeld) = await OpenTunnelStreamAsync(
                        proxyClient.Id,
                        target,
                        OperationTimeout,
                        token).ConfigureAwait(false);
                }
                catch (TunnelTransportException ex)
                {
                    Logger.LogWarning(ex, "Tunnel transport failed while connecting stream {Id} to {Target}", proxyClient.Id, target);
                    await SendConnectFailedQuietlyAsync(proxyClient, MuxConnectStatus.GeneralFailure, token).ConfigureAwait(false);
                    return;
                }
                catch (SharkException ex)
                {
                    Logger.LogWarning(ex, "Failed to obtain tunnel for stream {Id} to {Target}", proxyClient.Id, target);
                    await SendConnectFailedQuietlyAsync(proxyClient, MuxConnectStatus.GeneralFailure, token).ConfigureAwait(false);
                    return;
                }

                proxyClient.AttachTunnel(tunnel);

                if (!openResult.Succeeded)
                {
                    // Target connect failed/timed out on a healthy tunnel — reply to local client and keep tunnel alive!
                    await SendConnectFailedQuietlyAsync(proxyClient, openResult.Status, token).ConfigureAwait(false);
                    return;
                }

                await using var tunnelStream = openResult.Stream!;
                await proxyClient.RunTunnelSessionAsync(tunnelStream, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Logger.LogDebug("Proxy client loop cancelled");
            }
            catch (Exception ex) when (ex is InvalidOperationException or Socks5.SocksException)
            {
                Logger.LogDebug(ex, "Local proxy request rejected for {Id}", proxyClient?.Id);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Proxy session failed for {Id}", proxyClient?.Id);
            }
            finally
            {
                if (leaseHeld && tunnel is not null)
                {
                    tunnel.ReleaseLease();
                }

                if (proxyClient is not null)
                {
                    RemoveClient(proxyClient);
                    proxyClient.Dispose();
                }
                else
                {
                    CloseClient(client);
                }
            }
        }

        private static async Task SendConnectFailedQuietlyAsync(
            ProxyClient proxyClient,
            MuxConnectStatus status,
            CancellationToken cancellationToken)
        {
            try
            {
                await proxyClient.SendConnectFailedAsync(status, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private static void CloseClient(TcpClient client)
        {
            try
            {
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch
            {
            }

            client.Dispose();
        }

        protected virtual ProxyClient CreateClient(int id, TcpClient tcp, ProxyProtocol protocol)
        {
            return CreateClient(id, tcp);
        }

        protected virtual ProxyClient CreateClient(int id, TcpClient tcp)
        {
            throw new NotSupportedException("Subclasses must override CreateClient.");
        }
    }
}
