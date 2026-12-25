using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net.Transport
{
    /// <summary>
    /// Server-side transport listener accepting incoming <see cref="ITransportConnection"/> instances.
    /// </summary>
    public interface ITransportListener : IAsyncDisposable
    {
        EndPoint LocalEndPoint { get; }
        ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default);
    }
}
