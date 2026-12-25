using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net.Transport
{
    /// <summary>
    /// Bidirectional byte stream exposed by an <see cref="ITransportConnection"/>.
    /// </summary>
    public interface ITransportStream : IAsyncDisposable
    {
        Stream AsStream();
        ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
        ValueTask FlushAsync(CancellationToken cancellationToken = default);
        ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default);
        void Abort();
    }
}
