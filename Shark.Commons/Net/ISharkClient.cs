using Shark.Data;
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net
{
    public interface ISharkClient : ISocketClient
    {
        IDictionary<int, ISocketClient> RemoteClients { get; }
        string TransportName { get; }
        bool CanRead { get; }
        bool Initialized { get; }

        int ChangeId(int id);

        Task<ISocketClient> ConnectToAsync(
            int id,
            IPAddress address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default);

        Task<ISocketClient> ConnectToAsync(
            int id,
            string address,
            int port,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default);

        Task<ISocketClient> ConnectToAsync(
            int id,
            IPEndPoint endPoint,
            RemoteType type = RemoteType.Tcp,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Executes the Shark v9 mutual ECDH + HKDF handshake and initializes session security.
        /// </summary>
        Task AuthAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Performs a secure 0-RTT Shark v9 handshake carrying the initial <c>CONNECT</c> request for stream
        /// <paramref name="id"/> (with transparent 1-RTT fallback if the server rotates tickets or rejects 0-RTT),
        /// returning the initial <c>CONNECTED</c> or <c>CONNECT_FAILED</c> block.
        /// </summary>
        Task<BlockData> FastConnectAsync(int id, HostData hostData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads and decrypts the next authenticated tunnel block, returning <c>null</c> on clean EOF.
        /// </summary>
        Task<BlockData?> ReadBlockAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Encrypts and writes an authenticated tunnel block in strict nonce/wire order.
        /// </summary>
        Task WriteBlockAsync(BlockData block, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends an authenticated <c>CONNECT</c> request for multiplexed stream <paramref name="id"/>.
        /// </summary>
        Task ProxyToAsync(int id, HostData hostData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends an authenticated <c>HALF_CLOSE</c> signal for multiplexed stream <paramref name="id"/>.
        /// </summary>
        Task SendHalfCloseAsync(int id, CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes multiplexed stream <paramref name="id"/> and schedules a <c>DISCONNECT</c> notification.
        /// </summary>
        void RemoveRemoteClient(int id);
    }
}
