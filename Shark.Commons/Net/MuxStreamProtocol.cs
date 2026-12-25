using Shark.Constants;
using Shark.Data;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net
{
    /// <summary>
    /// Transport-agnostic wire codec for per-flow Shark v9 streams over any <see cref="Transport.ITransport"/>
    /// with <see cref="Transport.ITransport.SupportsNativeStreamMultiplexing"/> = <c>true</c>.
    /// Request Header (<c>8 + AddrLen</c> bytes, little-endian):
    ///   [0..1] ushort Magic      = 0x5351 ('S','Q')
    ///   [2]    byte   Version    = 9
    ///   [3]    byte   RemoteType (0 = Tcp, 1 = Udp)
    ///   [4..5] ushort Port       (&gt; 0 for Tcp)
    ///   [6..7] ushort AddrLen    (0..255; &gt; 0 for Tcp)
    ///   [8..]  UTF-8 Address bytes
    /// Connect Reply (2 bytes):
    ///   [0]    byte   Status     (<see cref="MuxConnectStatus"/>)
    ///   [1]    byte   Reserved   = 0x00
    /// UDP Datagram Frame:
    ///   [0..1] ushort Length LE  (1..65535)
    ///   [2..]  UdpPackData bytes
    /// </summary>
    [SkipLocalsInit]
    public static class MuxStreamProtocol
    {
        public const int RequestHeaderSize = 8;
        public const int ReplySize = 2;
        public const int MaxAddressLength = 255;
        public const int UdpFrameHeaderSize = 2;

        public static async ValueTask WriteConnectRequestAsync(
            Stream stream,
            HostData target,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(target);
            target.Validate();

            string address = target.Address ?? string.Empty;
            int addrByteLen = string.IsNullOrEmpty(address) ? 0 : Encoding.UTF8.GetByteCount(address);
            if (addrByteLen > MaxAddressLength)
            {
                throw new SharkException($"Target address exceeds maximum length of {MaxAddressLength} UTF-8 bytes.");
            }

            if (target.Type == RemoteType.Tcp && (addrByteLen == 0 || target.Port == 0))
            {
                throw new SharkException("TCP connect request requires non-empty address and non-zero port.");
            }

            int totalLen = RequestHeaderSize + addrByteLen;
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                var span = rented.AsSpan(0, totalLen);
                BinaryPrimitives.WriteUInt16LittleEndian(span[0..2], SharkDefaults.MuxStreamMagic);
                span[2] = SharkDefaults.ProtocolVersion;
                span[3] = (byte)target.Type;
                BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], target.Port);
                BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], (ushort)addrByteLen);
                if (addrByteLen > 0)
                {
                    Encoding.UTF8.GetBytes(address, span.Slice(RequestHeaderSize, addrByteLen));
                }

                await stream.WriteAsync(rented.AsMemory(0, totalLen), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async ValueTask<HostData> ReadConnectRequestAsync(
            Stream stream,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] rented = ArrayPool<byte>.Shared.Rent(RequestHeaderSize + MaxAddressLength);
            try
            {
                try
                {
                    await stream.ReadExactlyAsync(rented.AsMemory(0, RequestHeaderSize), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (EndOfStreamException ex)
                {
                    throw new SharkException("Multiplexed stream ended before connect request header was complete.", ex);
                }

                var header = rented.AsSpan(0, RequestHeaderSize);
                ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header[0..2]);
                byte version = header[2];
                byte remoteTypeByte = header[3];
                ushort port = BinaryPrimitives.ReadUInt16LittleEndian(header[4..6]);
                ushort addrLen = BinaryPrimitives.ReadUInt16LittleEndian(header[6..8]);

                if (magic != SharkDefaults.MuxStreamMagic || version != SharkDefaults.ProtocolVersion)
                {
                    throw new SharkException($"Invalid multiplexed stream header (magic=0x{magic:X4}, version={version}).");
                }

                if (remoteTypeByte > (byte)RemoteType.Udp)
                {
                    throw new SharkException($"Unsupported remote type 0x{remoteTypeByte:X2}.");
                }

                if (addrLen > MaxAddressLength)
                {
                    throw new SharkException($"Target address length {addrLen} exceeds maximum {MaxAddressLength}.");
                }

                var remoteType = (RemoteType)remoteTypeByte;
                if (remoteType == RemoteType.Tcp && (addrLen == 0 || port == 0))
                {
                    throw new SharkException("TCP connect request requires non-empty address and non-zero port.");
                }

                string address = string.Empty;
                if (addrLen > 0)
                {
                    try
                    {
                        await stream.ReadExactlyAsync(rented.AsMemory(RequestHeaderSize, addrLen), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw new SharkException("Multiplexed stream ended before connect request address was complete.", ex);
                    }

                    address = Encoding.UTF8.GetString(rented.AsSpan(RequestHeaderSize, addrLen));
                }

                var host = new HostData
                {
                    Address = address,
                    Port = port,
                    Type = remoteType
                };
                host.Validate();
                return host;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async ValueTask WriteConnectReplyAsync(
            Stream stream,
            MuxConnectStatus status,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] rented = ArrayPool<byte>.Shared.Rent(ReplySize);
            try
            {
                rented[0] = (byte)status;
                rented[1] = 0;
                await stream.WriteAsync(rented.AsMemory(0, ReplySize), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async ValueTask<MuxConnectStatus> ReadConnectReplyAsync(
            Stream stream,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] rented = ArrayPool<byte>.Shared.Rent(ReplySize);
            try
            {
                try
                {
                    await stream.ReadExactlyAsync(rented.AsMemory(0, ReplySize), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (EndOfStreamException ex)
                {
                    throw new SharkException("Multiplexed stream ended before connect reply was received.", ex);
                }

                return (MuxConnectStatus)rented[0];
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async ValueTask WriteUdpDatagramAsync(
            Stream stream,
            ReadOnlyMemory<byte> udpPackBytes,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            if (udpPackBytes.IsEmpty || udpPackBytes.Length > SharkDefaults.MaxUdpDatagramLength)
            {
                throw new SharkException(
                    $"UDP datagram length ({udpPackBytes.Length}) must be between 1 and {SharkDefaults.MaxUdpDatagramLength} bytes.");
            }

            int totalLength = UdpFrameHeaderSize + udpPackBytes.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
            try
            {
                BinaryPrimitives.WriteUInt16LittleEndian(rented.AsSpan(0, UdpFrameHeaderSize), (ushort)udpPackBytes.Length);
                udpPackBytes.Span.CopyTo(rented.AsSpan(UdpFrameHeaderSize, udpPackBytes.Length));
                await stream.WriteAsync(rented.AsMemory(0, totalLength), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Reads the next length-prefixed UDP datagram into <paramref name="destination"/>.
        /// Returns <c>0</c> on clean EOF at a datagram boundary.
        /// </summary>
        public static async ValueTask<int> ReadUdpDatagramAsync(
            Stream stream,
            Memory<byte> destination,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(UdpFrameHeaderSize);
            try
            {
                int firstRead = await stream.ReadAsync(headerBuf.AsMemory(0, UdpFrameHeaderSize), cancellationToken)
                    .ConfigureAwait(false);
                if (firstRead == 0)
                {
                    return 0;
                }

                if (firstRead < UdpFrameHeaderSize)
                {
                    try
                    {
                        await stream.ReadExactlyAsync(headerBuf.AsMemory(firstRead, UdpFrameHeaderSize - firstRead), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw new SharkException("UDP stream ended mid-length prefix.", ex);
                    }
                }

                int packetLength = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf.AsSpan(0, UdpFrameHeaderSize));
                if (packetLength == 0 || packetLength > destination.Length)
                {
                    throw new SharkException(
                        $"UDP datagram length {packetLength} is invalid or exceeds buffer capacity {destination.Length}.");
                }

                try
                {
                    await stream.ReadExactlyAsync(destination[..packetLength], cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException ex)
                {
                    throw new SharkException("UDP stream ended mid-datagram payload.", ex);
                }

                return packetLength;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
            }
        }

        public static MuxConnectStatus MapSocketErrorToStatus(SocketError error) => error switch
        {
            SocketError.Success => MuxConnectStatus.Connected,
            SocketError.NetworkUnreachable => MuxConnectStatus.NetworkUnreachable,
            SocketError.HostUnreachable or SocketError.HostNotFound => MuxConnectStatus.HostUnreachable,
            SocketError.ConnectionRefused => MuxConnectStatus.ConnectionRefused,
            SocketError.TimedOut => MuxConnectStatus.TimedOut,
            _ => MuxConnectStatus.GeneralFailure
        };
    }
}
