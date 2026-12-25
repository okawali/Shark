using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net
{
    public interface ISocketClient : IDisposable
    {
        IServiceProvider ServiceProvider { get; }
        bool Disposed { get; }
        int Id { get; }
        ILogger Logger { get; }
        event Action<ISocketClient>? RemoteDisconnected;

        ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
        Task FlushAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Signals write-side half-close (TCP FIN / QUIC CompleteWrites) when supported by the underlying transport.
        /// </summary>
        void ShutdownSend() { }
    }
}
