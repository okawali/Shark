using Shark.Data;
using Shark.Net;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Net
{
    /// <summary>
    /// Transport-agnostic authenticated tunnel connection (TCP framed multiplexing or native-multiplexed
    /// <see cref="Shark.Net.Transport.ITransport"/> plugin such as QUIC) managed by
    /// <see cref="Proxy.ProxyServer"/>'s least-loaded connection pool.
    /// </summary>
    internal interface ITunnelClient : ISharkClient, IAsyncDisposable
    {
        /// <summary>
        /// Number of active/leased proxy streams currently assigned to this tunnel.
        /// </summary>
        int ActiveStreamCount { get; }

        /// <summary>
        /// Gets a value indicating whether this tunnel is authenticated, open, and eligible to accept new leases.
        /// </summary>
        bool IsHealthy { get; }

        /// <summary>
        /// Raised when the underlying tunnel connection closes or faults.
        /// </summary>
        event Action<ITunnelClient>? TunnelClosed;

        /// <summary>
        /// Atomically reserves a stream lease on this tunnel so idle-close cannot race a newly assigned stream.
        /// </summary>
        bool TryAcquireLease();

        /// <summary>
        /// Releases a stream lease previously acquired via <see cref="TryAcquireLease"/>.
        /// </summary>
        void ReleaseLease();

        /// <summary>
        /// Connects to the remote Shark server, executes v9 mutual authentication, and starts background loops.
        /// </summary>
        Task ConnectAndAuthenticateAsync(ServerEndpoint remote, CancellationToken cancellationToken = default);

        /// <summary>
        /// Connects to the remote Shark server, executes a secure 0-RTT (or 1-RTT fallback) Shark v9 handshake
        /// piggybacking the initial proxy stream <paramref name="streamId"/> to <paramref name="target"/>,
        /// starts background loops, invokes <paramref name="onAuthenticated"/> so the tunnel can be published
        /// to the pool immediately, and returns the opened first stream result.
        /// </summary>
        Task<TunnelOpenResult> ConnectAndOpenFirstStreamAsync(
            ServerEndpoint remote,
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            Action<ITunnelClient>? onAuthenticated = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Opens a new proxied TCP or UDP stream over this already-authenticated tunnel.
        /// Throws <see cref="TunnelTransportException"/> only when the underlying tunnel connection itself fails;
        /// returns <see cref="TunnelOpenResult.Failure"/> for per-target failures or timeouts.
        /// </summary>
        Task<TunnelOpenResult> OpenStreamAsync(
            int streamId,
            HostData target,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken = default);
    }
}
