using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Options;
using System;
using System.Net.Sockets;

namespace Shark.Client.Proxy
{
    internal sealed class MixedProxyServer(
        IServiceProvider serviceProvider,
        IOptions<BindingOptions> bindingOptions,
        IOptions<ProxyRemoteOptions> proxyOptions,
        ILogger<MixedProxyServer> logger) : BaseSocketProxyServer(ProxyProtocol.Mixed, serviceProvider, bindingOptions, proxyOptions)
    {
        public override ILogger Logger { get; } = logger;

        protected override ProxyClient CreateClient(int id, TcpClient tcp)
        {
            return ActivatorUtilities.CreateInstance<MixedProxyClient>(ServiceProvider, id, tcp, this);
        }
    }
}
