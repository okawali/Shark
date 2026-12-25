using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Client.Proxy.Http;
using Shark.Client.Proxy.Socks5;
using Shark.Options;
using System;
using System.Net.Sockets;

namespace Shark.Client.Proxy
{
    /// <summary>
    /// Unified multi-endpoint proxy server supporting simultaneous <see cref="ProxyProtocol.Mixed"/>,
    /// <see cref="ProxyProtocol.Socks5"/>, and <see cref="ProxyProtocol.Http"/> listeners sharing
    /// one upstream <see cref="ProxyServer"/> tunnel pool.
    /// </summary>
    internal sealed class UnifiedSocketProxyServer(
        IServiceProvider serviceProvider,
        IOptions<BindingOptions> bindingOptions,
        IOptions<ProxyEndpointsOptions> endpointsOptions,
        IOptions<ProxyRemoteOptions> proxyOptions,
        ILogger<UnifiedSocketProxyServer> logger)
        : BaseSocketProxyServer(endpointsOptions.Value.Endpoints, serviceProvider, bindingOptions, proxyOptions)
    {
        public override ILogger Logger { get; } = logger;

        protected override ProxyClient CreateClient(int id, TcpClient tcp, ProxyProtocol protocol)
        {
            return protocol switch
            {
                ProxyProtocol.Socks5 => ActivatorUtilities.CreateInstance<Socks5Client>(ServiceProvider, id, tcp, this),
                ProxyProtocol.Http => ActivatorUtilities.CreateInstance<HttpProxyClient>(ServiceProvider, id, tcp, this),
                ProxyProtocol.Mixed => ActivatorUtilities.CreateInstance<MixedProxyClient>(ServiceProvider, id, tcp, this),
                _ => throw new InvalidOperationException($"Unsupported proxy protocol '{protocol}'.")
            };
        }
    }
}
