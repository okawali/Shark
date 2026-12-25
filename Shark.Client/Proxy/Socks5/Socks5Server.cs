using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Options;
using System;
using System.Net.Sockets;

namespace Shark.Client.Proxy.Socks5
{
    internal sealed class Socks5Server(
        IServiceProvider serviceProvider,
        IOptions<BindingOptions> bindingOptions,
        IOptions<ProxyRemoteOptions> proxyOptions,
        ILogger<Socks5Server> logger) : BaseSocketProxyServer(ProxyProtocol.Socks5, serviceProvider, bindingOptions, proxyOptions)
    {
        public override ILogger Logger { get; } = logger;

        protected override ProxyClient CreateClient(int id, TcpClient tcp)
        {
            return ActivatorUtilities.CreateInstance<Socks5Client>(ServiceProvider, id, tcp, this);
        }
    }
}
