using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net.Transport
{
    /// <summary>
    /// Active tunnel transport connection produced by <see cref="ITransport.ConnectAsync"/>
    /// or <see cref="ITransportListener.AcceptAsync"/>.
    /// </summary>
    public interface ITransportConnection : IAsyncDisposable
    {
        EndPoint? RemoteEndPoint { get; }
        EndPoint? LocalEndPoint { get; }

        /// <summary>
        /// <c>true</c> when the underlying transport natively multiplexes independent bidirectional streams
        /// (for example, QUIC); <c>false</c> when the connection carries a single primary byte stream (for example, TCP).
        /// </summary>
        bool SupportsNativeStreamMultiplexing { get; }

        /// <summary>
        /// Optional transport-level channel binding bytes (for example, server TLS certificate SHA-256)
        /// bound into the Shark v9 mutual handshake transcript to prevent active TLS MITM.
        /// </summary>
        ReadOnlyMemory<byte> ChannelBinding { get; }

        ValueTask<ITransportStream> OpenStreamAsync(CancellationToken cancellationToken = default);
        ValueTask<ITransportStream> AcceptStreamAsync(CancellationToken cancellationToken = default);
        ValueTask CloseAsync(long errorCode = 0, CancellationToken cancellationToken = default);
    }
}
