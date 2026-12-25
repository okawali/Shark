using Shark.Data;
using Shark.Net;
using Shark.Net.Transport;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Net
{
    /// <summary>
    /// Native per-flow bidirectional <see cref="ITransportStream"/> implementation of <see cref="ITunnelStream"/>
    /// for any <see cref="ITransport"/> with <see cref="ITransport.SupportsNativeStreamMultiplexing"/> = <c>true</c>
    /// (for example, the <c>Shark.Quic</c> plugin). Zero extra framing for TCP; length-prefixed
    /// <see cref="MuxStreamProtocol"/> datagrams for SOCKS5 UDP relay associations.
    /// </summary>
    [SkipLocalsInit]
    internal sealed class MuxTunnelStream : ITunnelStream
    {
        private readonly ITransportStream _stream;
        private int _writesCompleted;
        private int _aborted;
        private int _disposed;

        public int StreamId { get; }
        public RemoteType RemoteType { get; }

        public MuxTunnelStream(int streamId, RemoteType remoteType, ITransportStream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            StreamId = streamId;
            RemoteType = remoteType;
            _stream = stream;
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            return _stream.ReadAsync(destination, cancellationToken);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return ValueTask.CompletedTask;
            }

            return _stream.WriteAsync(buffer, cancellationToken);
        }

        public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _writesCompleted, 1) == 0 && Volatile.Read(ref _disposed) == 0)
            {
                return _stream.CompleteWritesAsync(cancellationToken);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<int> ReadDatagramAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            return MuxStreamProtocol.ReadUdpDatagramAsync(_stream.AsStream(), destination, cancellationToken);
        }

        public ValueTask WriteDatagramAsync(ReadOnlyMemory<byte> udpPackBytes, CancellationToken cancellationToken = default)
        {
            return MuxStreamProtocol.WriteUdpDatagramAsync(_stream.AsStream(), udpPackBytes, cancellationToken);
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _stream.Abort();
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // For UDP associations or unfinished streams, abort immediately so the server releases remote sockets immediately.
            if (RemoteType == RemoteType.Udp || Volatile.Read(ref _writesCompleted) == 0)
            {
                if (Interlocked.Exchange(ref _aborted, 1) == 0)
                {
                    try
                    {
                        _stream.Abort();
                    }
                    catch
                    {
                    }
                }
            }

            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
