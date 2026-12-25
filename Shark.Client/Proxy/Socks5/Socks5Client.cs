using Microsoft.Extensions.Logging;
using Shark.Client.Net;
using Shark.Client.Proxy.Socks5.Constants;
using Shark.Constants;
using Shark.Data;
using Shark.Net.Client;
using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using static Shark.Client.Proxy.PipeConstants;

namespace Shark.Client.Proxy.Socks5
{
    [SkipLocalsInit]
    internal sealed class Socks5Client : ProxyClient
    {
        private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

        private static readonly byte[] AuthSuccessReply = [Socks.VERSION, SocksAuthType.NO_AUTH];
        private static readonly byte[] AuthUnavailableReply = [Socks.VERSION, SocksAuthType.UNAVAILABLE];
        private static readonly byte[] ConnectSuccessReply = Socks5Response.CreateReplyBytes(SocksResponse.SUCCESS);

        private readonly ProxySocketSession _session;

        private Socks5Request? _request;
        private Socket? _udp;
        private HostData? _target;
        private IPAddress? _udpClientAddress;
        private IPAddress? _expectedUdpHintAddress;
        private volatile IPEndPoint? _lastEndpoint;

        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }

        public Socks5Client(
            int id,
            TcpClient tcp,
            IProxyServer server,
            ILogger<Socks5Client> logger,
            IServiceProvider serviceProvider)
            : this(id, new ProxySocketSession(tcp), server, logger, serviceProvider)
        {
        }

        internal Socks5Client(
            int id,
            ProxySocketSession session,
            IProxyServer server,
            ILogger<Socks5Client> logger,
            IServiceProvider serviceProvider) : base(id, server)
        {
            Logger = logger;
            ServiceProvider = serviceProvider;
            _session = session;
        }

        public override async Task<HostData> StartAndProcessRequest(CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
            var ct = linkedCts.Token;

            _session.EnsureReaderStarted(Logger, Id);

            byte[] header = await ReadBytesAsync(2, ct).ConfigureAwait(false);
            if (header[0] != Socks.VERSION)
            {
                throw new SocksException($"Unsupported SOCKS version 0x{header[0]:X2}.");
            }

            byte[] methods = await ReadBytesAsync(header[1], ct).ConfigureAwait(false);
            bool supportsNoAuth = false;
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i] == SocksAuthType.NO_AUTH)
                {
                    supportsNoAuth = true;
                    break;
                }
            }

            await _session.Stream.WriteAsync(supportsNoAuth ? AuthSuccessReply : AuthUnavailableReply, ct).ConfigureAwait(false);
            await _session.Stream.FlushAsync(ct).ConfigureAwait(false);

            if (!supportsNoAuth)
            {
                _session.ShutdownSendQuietly();
                Logger.LogDebug("SOCKS5 client {Id} did not offer NO_AUTH method", Id);
                throw new SocksException("No acceptable SOCKS5 authentication method.");
            }

            return await ProcessRequestAsync(ct).ConfigureAwait(false);
        }

        private async Task<HostData> ProcessRequestAsync(CancellationToken ct)
        {
            _request = await ReadRequestAsync(ct).ConfigureAwait(false);

            if (_request.Command == SocksCommand.CONNECT)
            {
                if (string.IsNullOrWhiteSpace(_request.Remote.Address)
                    || _request.Remote.Port == 0
                    || ContainsControlOrWhitespace(_request.Remote.Address))
                {
                    await SendReplyAndCompleteReaderAsync(SocksResponse.GENERAL_FAILURE, ct).ConfigureAwait(false);
                    throw new SocksException("SOCKS5 CONNECT requires a valid target address and non-zero port.");
                }

                _target = new HostData
                {
                    Address = _request.Remote.Address,
                    Port = _request.Remote.Port,
                    Type = RemoteType.Tcp
                };

                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("Connecting to {Target}, {Id}", _target, Id);
                }

                return _target;
            }

            if (_request.Command == SocksCommand.UDP)
            {
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("Configuring SOCKS5 UDP relay, {Id}", Id);
                }

                _target = new HostData
                {
                    Address = _request.Remote.Address,
                    Port = _request.Remote.Port,
                    Type = RemoteType.Udp
                };

                // RFC 1928 §7: if client supplies an explicit non-zero DST.ADDR IP, restrict UDP source to that IP as well.
                if ((_request.Remote.AddressType == SocksAddressType.IPV4 || _request.Remote.AddressType == SocksAddressType.IPV6)
                    && IPAddress.TryParse(_request.Remote.Address, out var dstIp))
                {
                    dstIp = dstIp.IsIPv4MappedToIPv6 ? dstIp.MapToIPv4() : dstIp;
                    if (!dstIp.Equals(IPAddress.Any) && !dstIp.Equals(IPAddress.IPv6Any))
                    {
                        _expectedUdpHintAddress = dstIp;
                    }
                }

                try
                {
                    BindUdp();
                }
                catch (SocketException ex)
                {
                    await SendReplyAndCompleteReaderAsync(SocksResponse.GENERAL_FAILURE, ct).ConfigureAwait(false);
                    throw new SocksException("Failed to bind local SOCKS5 UDP relay socket.", ex);
                }

                _session.SuppressReadErrorLogging = true;
                return _target;
            }

            await SendReplyAndCompleteReaderAsync(SocksResponse.COMMAND_NOT_SUPPORTED, ct).ConfigureAwait(false);
            throw new SocksException($"Unsupported SOCKS5 command 0x{_request.Command:X2}.");
        }

        private static bool ContainsControlOrWhitespace(string value)
        {
            foreach (char c in value)
            {
                if (c <= 0x20 || c == 0x7F)
                {
                    return true;
                }
            }

            return false;
        }

        private async Task<Socks5Request> ReadRequestAsync(CancellationToken ct)
        {
            // Read fixed 4-byte prefix [VER, CMD, RSV, ATYP] first so invalid VER/RSV/ATYP fail immediately.
            byte[] header = await ReadBytesAsync(4, ct).ConfigureAwait(false);
            if (header[0] != Socks.VERSION || header[2] != 0x00)
            {
                await SendReplyAndCompleteReaderAsync(SocksResponse.GENERAL_FAILURE, ct).ConfigureAwait(false);
                throw new SocksException($"Invalid SOCKS5 request header (VER=0x{header[0]:X2}, RSV=0x{header[2]:X2}).");
            }

            byte atyp = header[3];
            byte[] fullRequest;

            switch (atyp)
            {
                case SocksAddressType.IPV4:
                {
                    byte[] body = await ReadBytesAsync(6, ct).ConfigureAwait(false); // 4B IPv4 + 2B port
                    fullRequest = Combine(header, body);
                    break;
                }
                case SocksAddressType.IPV6:
                {
                    byte[] body = await ReadBytesAsync(18, ct).ConfigureAwait(false); // 16B IPv6 + 2B port
                    fullRequest = Combine(header, body);
                    break;
                }
                case SocksAddressType.DOMAIN:
                {
                    byte[] lenByte = await ReadBytesAsync(1, ct).ConfigureAwait(false);
                    int domainLen = lenByte[0];
                    if (domainLen == 0)
                    {
                        await SendReplyAndCompleteReaderAsync(SocksResponse.GENERAL_FAILURE, ct).ConfigureAwait(false);
                        throw new SocksException("SOCKS5 domain length must be greater than 0.");
                    }

                    byte[] body = await ReadBytesAsync(domainLen + 2, ct).ConfigureAwait(false);
                    fullRequest = new byte[5 + body.Length];
                    Buffer.BlockCopy(header, 0, fullRequest, 0, 4);
                    fullRequest[4] = lenByte[0];
                    Buffer.BlockCopy(body, 0, fullRequest, 5, body.Length);
                    break;
                }
                default:
                    await SendReplyAndCompleteReaderAsync(SocksResponse.ADDRESS_TYPE_NOT_SUPPORTED, ct).ConfigureAwait(false);
                    throw new SocksException($"Unsupported SOCKS5 address type 0x{atyp:X2}.");
            }

            return Socks5Request.FormBytes(fullRequest);
        }

        private static byte[] Combine(byte[] first, byte[] second)
        {
            byte[] result = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, result, 0, first.Length);
            Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
            return result;
        }

        private async Task<byte[]> ReadBytesAsync(int count, CancellationToken ct)
        {
            // Short-circuit 0-byte reads (e.g. NMETHODS == 0) so we immediately reply [0x05, 0xFF] instead of hanging.
            if (count == 0)
            {
                return [];
            }

            var reader = _session.Pipe.Reader;
            while (true)
            {
                ReadResult read = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;

                if (buffer.Length >= count)
                {
                    ReadOnlySequence<byte> slice = buffer.Slice(0, count);
                    byte[] resultBytes = slice.ToArray();
                    reader.AdvanceTo(slice.End);
                    return resultBytes;
                }

                // Two-arg AdvanceTo(consumed, examined) prevents 100% CPU busy-spin on partial TCP reads.
                reader.AdvanceTo(buffer.Start, buffer.End);

                if (read.IsCompleted || read.IsCanceled)
                {
                    reader.Complete();
                    throw new SocksException("SOCKS5 client closed before sending expected bytes.");
                }
            }
        }

        private void BindUdp()
        {
            var localAddress = ((IPEndPoint)_session.Client.Client.LocalEndPoint!).Address;
            var remoteAddress = ((IPEndPoint)_session.Client.Client.RemoteEndPoint!).Address;
            localAddress = localAddress.IsIPv4MappedToIPv6 ? localAddress.MapToIPv4() : localAddress;
            _udpClientAddress = remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress;

            // Do NOT force DontFragment so standard-MTU and EDNS0/DNSSEC UDP packets up to 65,535 bytes pass cleanly.
            var udp = new Socket(localAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        udp.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null);
                    }
                    catch
                    {
                    }
                }

                udp.Bind(new IPEndPoint(localAddress, 0));
            }
            catch
            {
                udp.Dispose();
                throw;
            }

            _udp = udp;
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("Bound SOCKS5 UDP relay on {LocalEndPoint}, {Id}", _udp.LocalEndPoint, Id);
            }
        }

        internal override async Task RunTunnelSessionAsync(ITunnelStream tunnelStream, CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
            var ct = linkedCts.Token;

            if (_target!.Type == RemoteType.Tcp)
            {
                // Send RFC 1928 0x00 reply with constant 0.0.0.0:0 strictly BEFORE starting downlink reads.
                await _session.Stream.WriteAsync(ConnectSuccessReply, ct).ConfigureAwait(false);
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("{Target} connected, {Id}", _target, Id);
                }

                await RunTcpBridgeAsync(_session.Pipe.Reader, _session.Stream, _session.Client.Client, tunnelStream, ct)
                    .ConfigureAwait(false);
                return;
            }

            // UDP Associate: reply with bound local UDP endpoint strictly BEFORE starting relay loops.
            byte[] udpReply = Socks5Response.FromRequest(_request!, (IPEndPoint)_udp!.LocalEndPoint!).ToBytes();
            await _session.Stream.WriteAsync(udpReply, ct).ConfigureAwait(false);
            await _session.Stream.FlushAsync(ct).ConfigureAwait(false);

            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("SOCKS5 UDP relay started, {Id}", Id);
            }

            using var udpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var controlTask = MonitorUdpControlConnectionAsync(udpCts);
            var uplinkTask = RunUdpUplinkAsync(tunnelStream, udpCts);
            var downlinkTask = RunUdpDownlinkAsync(tunnelStream, udpCts);

            await Task.WhenAll(controlTask, uplinkTask, downlinkTask).ConfigureAwait(false);
        }

        internal override async Task SendConnectFailedAsync(MuxConnectStatus status, CancellationToken cancellationToken = default)
        {
            byte replyCode = SocksResponse.FromMuxStatus(status);
            await SendReplyAndCompleteReaderAsync(replyCode, cancellationToken).ConfigureAwait(false);
            Logger.LogWarning("Connect to {Target} failed ({Status}), {Id}", _target, status, Id);
        }

        private async Task SendReplyAndCompleteReaderAsync(byte replyCode, CancellationToken ct)
        {
            try
            {
                byte[] reply = Socks5Response.CreateReplyBytes(replyCode);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _session.LifetimeToken);
                await _session.Stream.WriteAsync(reply, linkedCts.Token).ConfigureAwait(false);
                await _session.Stream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                _session.ShutdownSendQuietly();
            }
            catch
            {
            }
            finally
            {
                try { _session.Pipe.Reader.Complete(); } catch { }
            }
        }

        /// <summary>
        /// RFC 1928 §7: A UDP association terminates strictly when the associated TCP control connection closes.
        /// </summary>
        private async Task MonitorUdpControlConnectionAsync(CancellationTokenSource udpCts)
        {
            var reader = _session.Pipe.Reader;
            var token = udpCts.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    ReadResult read = await reader.ReadAsync(token).ConfigureAwait(false);
                    reader.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted || read.IsCanceled)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "SOCKS5 UDP TCP control connection closed for {Id}", Id);
                }
            }
            finally
            {
                try { reader.Complete(); } catch { }
                CancelSessionQuietly(udpCts);
            }
        }

        private async Task RunUdpUplinkAsync(ITunnelStream tunnelStream, CancellationTokenSource udpCts)
        {
            byte[] receiveBuffer = ArrayPool<byte>.Shared.Rent(UdpBufferSize);
            var token = udpCts.Token;
            var udp = _udp!;
            var remoteEndPoint = new IPEndPoint(
                udp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

            try
            {
                while (!token.IsCancellationRequested)
                {
                    SocketReceiveMessageFromResult read;
                    try
                    {
                        read = await udp.ReceiveMessageFromAsync(
                            receiveBuffer.AsMemory(0, UdpBufferSize),
                            SocketFlags.None,
                            remoteEndPoint,
                            token).ConfigureAwait(false);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.ConnectionRefused)
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug(ex, "Dropped a transient UDP receive error for {Id}", Id);
                        }
                        continue;
                    }

                    if ((read.SocketFlags & SocketFlags.Truncated) != 0
                        || !Socks5UdpRelayRequest.TryGetRelayData(receiveBuffer.AsMemory(0, read.ReceivedBytes), out var data))
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug("Dropped an invalid, fragmented, port-0, or oversized SOCKS5 UDP packet for {Id}", Id);
                        }
                        continue;
                    }

                    var remote = (IPEndPoint)read.RemoteEndPoint;
                    var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
                    var knownEndpoint = _lastEndpoint;

                    // Strictly verify UDP sender against TCP peer IP, optional explicit DST.ADDR hint, and DST.PORT / learned port.
                    if (!address.Equals(_udpClientAddress)
                        || (_expectedUdpHintAddress is not null && !address.Equals(_expectedUdpHintAddress))
                        || (_target!.Port != 0 && remote.Port != _target.Port)
                        || (knownEndpoint is not null && remote.Port != knownEndpoint.Port))
                    {
                        continue;
                    }

                    if (knownEndpoint is null)
                    {
                        _lastEndpoint = new IPEndPoint(address, remote.Port);
                    }

                    await tunnelStream.WriteDatagramAsync(data, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "SOCKS5 UDP uplink stopped for {Id}", Id);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(receiveBuffer);
                CancelSessionQuietly(udpCts);
            }
        }

        private async Task RunUdpDownlinkAsync(ITunnelStream tunnelStream, CancellationTokenSource udpCts)
        {
            byte[] sendBuffer = ArrayPool<byte>.Shared.Rent(UdpBufferSize);
            var token = udpCts.Token;
            var udp = _udp!;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    int payloadLen = await tunnelStream.ReadDatagramAsync(
                        sendBuffer.AsMemory(Socks5UdpRelayRequest.HeaderSize, UdpBufferSize - Socks5UdpRelayRequest.HeaderSize),
                        token).ConfigureAwait(false);

                    if (payloadLen == 0)
                    {
                        break;
                    }

                    var endpoint = _lastEndpoint;
                    if (endpoint is null
                        || !SocksRemote.TryGetHeaderLength(sendBuffer.AsSpan(Socks5UdpRelayRequest.HeaderSize, payloadLen), out _))
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug("Dropped invalid UDP reply for {Id}", Id);
                        }
                        continue;
                    }

                    sendBuffer.AsSpan(0, Socks5UdpRelayRequest.HeaderSize).Clear();
                    try
                    {
                        await udp.SendToAsync(
                            sendBuffer.AsMemory(0, payloadLen + Socks5UdpRelayRequest.HeaderSize),
                            SocketFlags.None,
                            endpoint,
                            token).ConfigureAwait(false);
                    }
                    catch (SocketException ex)
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug(ex, "Dropped UDP reply that could not be delivered for {Id}", Id);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "SOCKS5 UDP downlink stopped for {Id}", Id);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sendBuffer);
                CancelSessionQuietly(udpCts);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _session.Dispose();
                _udp?.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadResult readResult = await _session.Pipe.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            long readLength = Math.Min(readResult.Buffer.Length, buffer.Length);
            ReadOnlySequence<byte> data = readResult.Buffer.Slice(0, readLength);
            data.CopyTo(buffer.Span);
            _session.Pipe.Reader.AdvanceTo(data.End);
            return (int)readLength;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return _session.Stream.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken = default)
        {
            return _session.Stream.FlushAsync(cancellationToken);
        }
    }
}
