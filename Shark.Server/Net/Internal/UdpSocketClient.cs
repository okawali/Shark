using Microsoft.Extensions.Logging;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    [SkipLocalsInit]
    internal sealed class UdpSocketClient : ISocketClient
    {
        public const int ReceiveBufferSize = SharkDefaults.MaxUdpDatagramLength + SocksRemote.IPv6HeaderSize;
        internal const int MaxAddressCacheEntries = 1_024;
        internal const long AddressCacheTtlMs = 5 * 60 * 1_000;

        private readonly record struct CachedEndPoint(IPEndPoint EndPoint, long ExpiresAtTick);

        private readonly ConcurrentDictionary<SocksRemote, CachedEndPoint> _addressMap = new();
        private readonly CancellationTokenSource _lifetimeCancellation;
        private readonly Socket _socket;
        private readonly long _idleTimeoutMs;
        private readonly TimeSpan _dnsTimeout;
        private readonly IPEndPoint _anyRemoteEndPoint;

        private long _lastActivityTick;
        private int _disposeState;

        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public int Id { get; }
        public ILogger Logger { get; }
        public IServiceProvider ServiceProvider { get; }
        public event Action<ISocketClient>? RemoteDisconnected;

        internal int CachedAddressCount => _addressMap.Count;

        public UdpSocketClient(
            int id,
            Socket socket,
            TimeSpan idleTimeout,
            TimeSpan dnsTimeout,
            IServiceProvider serviceProvider,
            ILogger<UdpSocketClient> logger,
            CancellationToken lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(socket);
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);

            Id = id;
            _socket = socket;
            _idleTimeoutMs = Math.Max(1, (long)idleTimeout.TotalMilliseconds);
            _dnsTimeout = dnsTimeout > TimeSpan.Zero ? dnsTimeout : SharkDefaults.ConnectTimeout;
            ServiceProvider = serviceProvider;
            Logger = logger;
            _lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            _anyRemoteEndPoint = new IPEndPoint(
                _socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
                0);
            _lastActivityTick = Environment.TickCount64;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TouchActivity() => Volatile.Write(ref _lastActivityTick, Environment.TickCount64);

        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);

            if (buffer.Length < SocksRemote.IPv6HeaderSize)
            {
                throw new ArgumentException("The receive buffer cannot hold a UDP address header.", nameof(buffer));
            }

            using var callerLink = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken)
                : null;
            CancellationToken effectiveToken = callerLink?.Token ?? _lifetimeCancellation.Token;

            // Fast zero-copy path when caller supplies a 64 KB + IPv6-header buffer; otherwise rent a 64 KB scratch buffer.
            bool canReceiveDirectly = buffer.Length >= ReceiveBufferSize;
            byte[]? rentedScratch = canReceiveDirectly
                ? null
                : ArrayPool<byte>.Shared.Rent(SharkDefaults.MaxUdpDatagramLength);

            try
            {
                while (true)
                {
                    effectiveToken.ThrowIfCancellationRequested();

                    long elapsedMs = Environment.TickCount64 - Volatile.Read(ref _lastActivityTick);
                    long remainingMs = _idleTimeoutMs - elapsedMs;
                    if (remainingMs <= 0)
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug("UDP association {Id} timed out after {TimeoutMs}ms of inactivity", Id, _idleTimeoutMs);
                        }
                        RemoteDisconnected?.Invoke(this);
                        return 0;
                    }

                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
                    idleCts.CancelAfter((int)Math.Min(remainingMs, int.MaxValue));

                    Memory<byte> receiveTarget = canReceiveDirectly
                        ? buffer.Slice(SocksRemote.IPv4HeaderSize, SharkDefaults.MaxUdpDatagramLength)
                        : rentedScratch.AsMemory(0, SharkDefaults.MaxUdpDatagramLength);

                    SocketReceiveFromResult result;
                    try
                    {
                        result = await _socket.ReceiveFromAsync(
                            receiveTarget,
                            SocketFlags.None,
                            _anyRemoteEndPoint,
                            idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!effectiveToken.IsCancellationRequested)
                    {
                        // Re-check bidirectional activity: WriteAsync may have refreshed _lastActivityTick!
                        if (Environment.TickCount64 - Volatile.Read(ref _lastActivityTick) >= _idleTimeoutMs)
                        {
                            if (Logger.IsEnabled(LogLevel.Debug))
                            {
                                Logger.LogDebug("UDP association {Id} timed out after {TimeoutMs}ms of inactivity", Id, _idleTimeoutMs);
                            }
                            return 0;
                        }
                        continue;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.ConnectionRefused)
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug(ex, "Dropped a transient UDP receive error for {Id}", Id);
                        }
                        continue;
                    }

                    TouchActivity();

                    var remote = (IPEndPoint)result.RemoteEndPoint;
                    var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
                    bool isIpv4 = address.AddressFamily == AddressFamily.InterNetwork;
                    int headerLength = isIpv4 ? SocksRemote.IPv4HeaderSize : SocksRemote.IPv6HeaderSize;
                    int totalLength = headerLength + result.ReceivedBytes;

                    if (totalLength > buffer.Length)
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug(
                                "Dropped a {TotalLength}-byte UDP datagram exceeding buffer capacity {Capacity} for {Id}",
                                totalLength,
                                buffer.Length,
                                Id);
                        }
                        continue;
                    }

                    if (canReceiveDirectly)
                    {
                        if (!isIpv4 && result.ReceivedBytes > 0)
                        {
                            // Shift right by 12 bytes for IPv6 header (Span.CopyTo safely handles overlap).
                            buffer.Span.Slice(SocksRemote.IPv4HeaderSize, result.ReceivedBytes)
                                .CopyTo(buffer.Span.Slice(headerLength, result.ReceivedBytes));
                        }
                    }
                    else if (result.ReceivedBytes > 0)
                    {
                        rentedScratch.AsSpan(0, result.ReceivedBytes)
                            .CopyTo(buffer.Span.Slice(headerLength, result.ReceivedBytes));
                    }

                    buffer.Span[0] = isIpv4 ? SocksRemoteType.IPV4 : SocksRemoteType.IPV6;
                    address.TryWriteBytes(buffer.Span.Slice(1, headerLength - 3), out _);
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.Span.Slice(headerLength - 2, 2), (ushort)remote.Port);
                    return totalLength;
                }
            }
            finally
            {
                if (rentedScratch is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedScratch);
                }
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);

            using var callerLink = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken)
                : null;
            CancellationToken effectiveToken = callerLink?.Token ?? _lifetimeCancellation.Token;

            if (!UdpPackData.TryParse(buffer, out var packData)
                || packData is null
                || packData.Remote.Port == 0
                || string.IsNullOrWhiteSpace(packData.Remote.Address)
                || packData.Data.Length > SharkDefaults.MaxUdpDatagramLength)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Dropped an invalid or oversized UDP packet for {Id}", Id);
                }
                return;
            }

            try
            {
                IPEndPoint? endPoint = await ResolveDestinationAsync(packData.Remote, effectiveToken).ConfigureAwait(false);
                if (endPoint is null)
                {
                    return;
                }

                await _socket.SendToAsync(packData.Data, SocketFlags.None, endPoint, effectiveToken).ConfigureAwait(false);
                TouchActivity();
            }
            catch (SocketException ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "Dropped a UDP datagram that could not be sent for {Id}", Id);
                }
            }
            catch (ArgumentException ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "Dropped an invalid UDP destination for {Id}", Id);
                }
            }
            catch (OperationCanceledException) when (!effectiveToken.IsCancellationRequested)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("UDP destination resolution timed out for {Id}", Id);
                }
            }
        }

        private async ValueTask<IPEndPoint?> ResolveDestinationAsync(SocksRemote remote, CancellationToken effectiveToken)
        {
            long now = Environment.TickCount64;
            if (_addressMap.TryGetValue(remote, out var cached))
            {
                if (now < cached.ExpiresAtTick)
                {
                    return cached.EndPoint;
                }

                _addressMap.TryRemove(remote, out _);
            }

            IPAddress? address;
            if (!IPAddress.TryParse(remote.Address, out address))
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
                dnsCts.CancelAfter(_dnsTimeout);

                IPAddress[] resolvedAddresses = await Dns.GetHostAddressesAsync(remote.Address, dnsCts.Token)
                    .ConfigureAwait(false);

                foreach (var candidate in resolvedAddresses)
                {
                    if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    {
                        address = candidate;
                        break;
                    }

                    if (address is null
                        && _socket.AddressFamily == AddressFamily.InterNetworkV6
                        && candidate.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        address = candidate;
                    }
                }
            }

            if (address?.IsIPv4MappedToIPv6 == true)
            {
                address = address.MapToIPv4();
            }

            if (address is null
                || (_socket.AddressFamily == AddressFamily.InterNetwork && address.AddressFamily != AddressFamily.InterNetwork))
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Dropped an unresolvable UDP destination {Address} for {Id}", remote.Address, Id);
                }
                return null;
            }

            var endPoint = new IPEndPoint(address, remote.Port);
            CacheDestination(remote, endPoint, now);
            return endPoint;
        }

        private void CacheDestination(SocksRemote remote, IPEndPoint endPoint, long now)
        {
            if (_addressMap.Count >= MaxAddressCacheEntries)
            {
                PruneAddressCache(now);
            }

            _addressMap[remote.Clone()] = new CachedEndPoint(endPoint, now + AddressCacheTtlMs);
        }

        private void PruneAddressCache(long now)
        {
            foreach (var entry in _addressMap)
            {
                if (now >= entry.Value.ExpiresAtTick)
                {
                    _addressMap.TryRemove(entry.Key, out _);
                }
            }

            if (_addressMap.Count < MaxAddressCacheEntries)
            {
                return;
            }

            // Still at capacity with live entries: evict 25% so cache stays strictly bounded.
            int toEvict = Math.Max(1, _addressMap.Count - (MaxAddressCacheEntries * 3 / 4));
            foreach (var entry in _addressMap)
            {
                if (_addressMap.TryRemove(entry.Key, out _) && --toEvict <= 0)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            try
            {
                _lifetimeCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _socket.Dispose();
            _lifetimeCancellation.Dispose();
            _addressMap.Clear();
            RemoteDisconnected = null;
        }
    }
}
