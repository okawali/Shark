using Microsoft.Extensions.Hosting;
using Shark.Net.Client;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client
{
    internal sealed class Worker(IProxyServer proxyServer) : BackgroundService
    {
        private readonly IProxyServer _proxyServer = proxyServer;

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return _proxyServer.Start(stoppingToken);
        }
    }
}
