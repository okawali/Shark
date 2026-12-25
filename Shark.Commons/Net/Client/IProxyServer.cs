using Microsoft.Extensions.Logging;
using Shark.Data;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net.Client
{
    public interface IProxyServer : IDisposable
    {
        IServiceProvider ServiceProvider { get; }
        ILogger Logger { get; }
        ServerEndpoint Remote { get; }
        bool Disposed { get; }
        IDictionary<int, ISharkClient> Sharks { get; }
        IDictionary<int, IProxyClient> Clients { get; }

        Task<ISharkClient> GetOrCreateSharkClient(CancellationToken cancellationToken = default);
        Task Start(CancellationToken token);

        void RemoveClient(IProxyClient client);
    }
}
