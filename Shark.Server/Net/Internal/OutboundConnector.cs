using Microsoft.Extensions.DependencyInjection;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    /// <summary>
    /// High-performance outbound TCP (dual-stack Happy Eyeballs with <c>TCP_NODELAY</c>)
    /// and 64 KB UDP socket factory shared across TCP and QUIC server transports.
    /// </summary>
    internal static class OutboundConnector
    {
        private static readonly TimeSpan HappyEyeballsStaggerDelay = TimeSpan.FromMilliseconds(250);

        public static async Task<Socket> ConnectTcpSocketAsync(
            string host,
            int port,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                throw new SharkException("Target TCP address must not be empty.");
            }

            if (port <= 0 || port > ushort.MaxValue)
            {
                throw new SharkException($"Target TCP port {port} is out of valid range (1..65535).");
            }

            var target = new HostData
            {
                Address = host.Trim(),
                Port = (ushort)port,
                Type = RemoteType.Tcp
            };
            target.Validate();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(connectTimeout);
            var ct = timeoutCts.Token;

            try
            {
                if (IPAddress.TryParse(target.Address, out var literalIp))
                {
                    return await ConnectSingleEndPointAsync(literalIp, target.Port, ct).ConfigureAwait(false);
                }

                IPAddress[] addresses = await Dns.GetHostAddressesAsync(target.Address, ct).ConfigureAwait(false);
                if (addresses.Length == 0)
                {
                    throw new SocketException((int)SocketError.HostNotFound);
                }

                if (addresses.Length == 1)
                {
                    return await ConnectSingleEndPointAsync(addresses[0], target.Port, ct).ConfigureAwait(false);
                }

                // Interleave IPv6 and IPv4 per RFC 8305 (Happy Eyeballs v2) and race attempts with a 250ms stagger.
                IPAddress[] ordered = InterleaveAddressFamilies(addresses);
                return await ConnectHappyEyeballsAsync(ordered, target.Port, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Connecting to {target.Address}:{target.Port} timed out after {connectTimeout}.",
                    ex);
            }
        }

        public static async Task<Socket> ConnectTcpSocketAsync(
            IPEndPoint endPoint,
            TimeSpan connectTimeout,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(endPoint);
            if (endPoint.Port <= 0 || endPoint.Port > ushort.MaxValue)
            {
                throw new SharkException($"Target TCP port {endPoint.Port} is out of valid range (1..65535).");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(connectTimeout);

            try
            {
                return await ConnectSingleEndPointAsync(endPoint.Address, endPoint.Port, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Connecting to {endPoint} timed out after {connectTimeout}.",
                    ex);
            }
        }

        public static ISocketClient CreateTcpSocketClient(
            int id,
            Socket connectedSocket,
            IServiceProvider serviceProvider,
            CancellationToken lifetimeToken)
        {
            return ActivatorUtilities.CreateInstance<DefaultSocketClient>(
                serviceProvider,
                id,
                connectedSocket,
                lifetimeToken);
        }

        public static UdpSocketClient CreateUdpClient(
            int id,
            IServiceProvider serviceProvider,
            TimeSpan idleTimeout,
            TimeSpan dnsTimeout,
            CancellationToken lifetimeToken)
        {
            var family = Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (family == AddressFamily.InterNetworkV6)
                {
                    socket.DualMode = true;
                }

                // Do NOT enable DontFragment so EDNS0/DNSSEC and large UDP datagrams pass cleanly.
                socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));

                return ActivatorUtilities.CreateInstance<UdpSocketClient>(
                    serviceProvider,
                    id,
                    socket,
                    idleTimeout,
                    dnsTimeout,
                    lifetimeToken);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static async Task<Socket> ConnectSingleEndPointAsync(
            IPAddress address,
            int port,
            CancellationToken ct)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            try
            {
                await socket.ConnectAsync(address, port, ct).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static async Task<Socket> ConnectHappyEyeballsAsync(
            IPAddress[] addresses,
            int port,
            CancellationToken ct)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var raceToken = raceCts.Token;

            var inFlight = new List<Task<Socket>>(Math.Min(addresses.Length, 4));
            Exception? lastException = null;
            int nextIndex = 0;

            try
            {
                while (nextIndex < addresses.Length || inFlight.Count > 0)
                {
                    if (nextIndex < addresses.Length)
                    {
                        inFlight.Add(ConnectSingleEndPointAsync(addresses[nextIndex++], port, raceToken));
                    }

                    Task<Socket>? winner = null;
                    if (nextIndex < addresses.Length)
                    {
                        using var staggerCts = CancellationTokenSource.CreateLinkedTokenSource(raceToken);
                        Task delayTask = Task.Delay(HappyEyeballsStaggerDelay, staggerCts.Token);
                        Task[] waitables = new Task[inFlight.Count + 1];
                        for (int i = 0; i < inFlight.Count; i++)
                        {
                            waitables[i] = inFlight[i];
                        }
                        waitables[inFlight.Count] = delayTask;

                        Task completed = await Task.WhenAny(waitables).ConfigureAwait(false);
                        if (ReferenceEquals(completed, delayTask))
                        {
                            // Stagger elapsed and no attempt succeeded yet: launch the next candidate address.
                            if (raceToken.IsCancellationRequested)
                            {
                                break;
                            }
                            continue;
                        }

                        await staggerCts.CancelAsync().ConfigureAwait(false);
                        winner = (Task<Socket>)completed;
                    }
                    else
                    {
                        winner = await Task.WhenAny(inFlight).ConfigureAwait(false);
                    }

                    inFlight.Remove(winner);
                    if (winner.IsCompletedSuccessfully)
                    {
                        Socket connectedSocket = winner.Result;
                        await raceCts.CancelAsync().ConfigureAwait(false);
                        ObserveRemainingAttempts(inFlight);
                        return connectedSocket;
                    }

                    lastException = winner.Exception?.GetBaseException() ?? lastException;
                }
            }
            catch
            {
                await raceCts.CancelAsync().ConfigureAwait(false);
                ObserveRemainingAttempts(inFlight);
                throw;
            }

            await raceCts.CancelAsync().ConfigureAwait(false);
            ObserveRemainingAttempts(inFlight);

            ct.ThrowIfCancellationRequested();
            if (lastException is not null)
            {
                throw lastException;
            }

            throw new SocketException((int)SocketError.HostUnreachable);
        }

        private static void ObserveRemainingAttempts(List<Task<Socket>> tasks)
        {
            foreach (var task in tasks)
            {
                _ = task.ContinueWith(
                    static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result.Dispose();
                        }
                        else
                        {
                            _ = t.Exception;
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            tasks.Clear();
        }

        private static IPAddress[] InterleaveAddressFamilies(IPAddress[] addresses)
        {
            var v6 = new List<IPAddress>(addresses.Length);
            var v4 = new List<IPAddress>(addresses.Length);

            foreach (var ip in addresses)
            {
                var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (Socket.OSSupportsIPv6)
                    {
                        v6.Add(normalized);
                    }
                }
                else if (normalized.AddressFamily == AddressFamily.InterNetwork)
                {
                    v4.Add(normalized);
                }
            }

            var interleaved = new IPAddress[v6.Count + v4.Count];
            int idx = 0, i6 = 0, i4 = 0;
            while (i6 < v6.Count || i4 < v4.Count)
            {
                if (i6 < v6.Count)
                {
                    interleaved[idx++] = v6[i6++];
                }
                if (i4 < v4.Count)
                {
                    interleaved[idx++] = v4[i4++];
                }
            }

            return interleaved.Length > 0 ? interleaved : addresses;
        }
    }
}
