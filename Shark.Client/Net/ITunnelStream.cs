using Shark.Constants;
using Shark.Data;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Net
{
    /// <summary>
    /// Exception indicating that the underlying Shark tunnel transport itself failed (as opposed to
    /// a single remote target failing to connect). Callers should retire the affected tunnel.
    /// </summary>
    internal sealed class TunnelTransportException : SharkException
    {
        public TunnelTransportException(string message) : base(message) { }
        public TunnelTransportException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Result of opening a single proxied flow over an authenticated <see cref="ITunnelClient"/>.
    /// </summary>
    internal readonly struct TunnelOpenResult
    {
        public ITunnelStream? Stream { get; }
        public MuxConnectStatus Status { get; }
        public bool Succeeded => Status == MuxConnectStatus.Connected && Stream is not null;

        private TunnelOpenResult(ITunnelStream? stream, MuxConnectStatus status)
        {
            Stream = stream;
            Status = status;
        }

        public static TunnelOpenResult Success(ITunnelStream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            return new TunnelOpenResult(stream, MuxConnectStatus.Connected);
        }

        public static TunnelOpenResult Failure(MuxConnectStatus status)
        {
            var effective = status == MuxConnectStatus.Connected
                ? MuxConnectStatus.GeneralFailure
                : status;
            return new TunnelOpenResult(null, effective);
        }
    }

    /// <summary>
    /// Transport-agnostic abstraction over a single proxied TCP flow or SOCKS5 UDP relay association
    /// (implemented by both multiplexed TCP <see cref="TcpTunnelStream"/> and native-mux <see cref="MuxTunnelStream"/>).
    /// </summary>
    internal interface ITunnelStream : IAsyncDisposable
    {
        int StreamId { get; }
        RemoteType RemoteType { get; }

        /// <summary>
        /// Reads raw proxied TCP bytes into <paramref name="destination"/>.
        /// Returns <c>0</c> on clean remote EOF (after draining all buffered inbound bytes).
        /// </summary>
        ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes raw proxied TCP bytes to the remote target.
        /// </summary>
        ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);

        /// <summary>
        /// Signals write-side half-close to the remote target (TCP <c>HALF_CLOSE</c> or transport <c>CompleteWritesAsync</c>).
        /// </summary>
        ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads the next complete SOCKS5 UDP relay payload (<c>SocksRemote + UDP payload</c>,
        /// without the 3-byte RSV/FRAG header) into <paramref name="destination"/>.
        /// Returns <c>0</c> on clean stream closure.
        /// </summary>
        ValueTask<int> ReadDatagramAsync(Memory<byte> destination, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends a complete SOCKS5 UDP relay payload (<c>SocksRemote + UDP payload</c>,
        /// without the 3-byte RSV/FRAG header).
        /// </summary>
        ValueTask WriteDatagramAsync(ReadOnlyMemory<byte> udpPackBytes, CancellationToken cancellationToken = default);

        /// <summary>
        /// Immediately aborts the stream on error or cancellation.
        /// </summary>
        void Abort();
    }
}
