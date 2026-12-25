using Shark.Client.Proxy.Socks5.Constants;
using Shark.Constants;
using Shark.Data;
using System;
using System.Buffers.Binary;

namespace Shark.Client.Proxy.Socks5
{
    public class Socks5Request
    {
        public byte Version { private set; get; } = Socks.VERSION;
        public byte Command { private set; get; }
        public byte RSV { private set; get; } = 0x00;
        public SocksRemote Remote { private set; get; } = new();

        public static Socks5Request FormBytes(byte[] buffer)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (buffer.Length < 4)
            {
                throw new SocksException("SOCKS5 request is too short.");
            }

            var request = new Socks5Request
            {
                Version = buffer[0],
                Command = buffer[1],
                RSV = buffer[2],
                Remote = SocksRemote.Parse(new Memory<byte>(buffer, 3, buffer.Length - 3), out _)
            };
            return request;
        }
    }

    public class Socks5UdpRelayRequest
    {
        public const int HeaderSize = UdpPackData.RelayHeaderSize;

        public short RSV { private set; get; } = 0x0000;
        public byte Frag { private set; get; }
        public UdpPackData Data { set; get; } = new();
        public bool Fragged => Frag != 0;

        public static Socks5UdpRelayRequest Parse(byte[] buffer)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (buffer.Length < HeaderSize || buffer[0] != 0 || buffer[1] != 0)
            {
                throw new ArgumentException("The SOCKS UDP header is invalid or incomplete.", nameof(buffer));
            }

            var result = new Socks5UdpRelayRequest
            {
                Frag = buffer[2],
                Data = UdpPackData.Parse(buffer.AsMemory(HeaderSize))
            };
            return result;
        }

        public static bool TryGetRelayData(ReadOnlyMemory<byte> buffer, out ReadOnlyMemory<byte> data)
        {
            data = default;
            if (buffer.Length < HeaderSize
                || buffer.Span[0] != 0
                || buffer.Span[1] != 0
                || buffer.Span[2] != 0)
            {
                return false;
            }

            ReadOnlySpan<byte> payload = buffer.Span[HeaderSize..];
            if (payload.Length > SharkDefaults.MaxUdpDatagramLength
                || !SocksRemote.TryGetHeaderLength(payload, out int addrHeaderLen))
            {
                return false;
            }

            // Drop datagrams targeting port 0 locally instead of forwarding invalid targets across the tunnel.
            if (BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(addrHeaderLen - 2, 2)) == 0)
            {
                return false;
            }

            data = buffer[HeaderSize..];
            return true;
        }
    }
}
