using Shark.Client.Proxy.Socks5.Constants;
using Shark.Client.Proxy.Socks5.Utils;
using Shark.Data;
using System;
using System.Net;
using System.Net.Sockets;

namespace Shark.Client.Proxy.Socks5
{
    public class Socks5Response
    {
        private static readonly SocksRemote ZeroIpv4Remote = new()
        {
            AddressType = SocksAddressType.IPV4,
            Address = "0.0.0.0",
            Port = 0
        };

        public byte Version { private set; get; } = Socks.VERSION;
        public byte Response { private set; get; }
        public byte RSV { private set; get; } = 0x00;
        public SocksRemote Remote { private set; get; } = ZeroIpv4Remote;

        /// <summary>
        /// Creates a standard 10-byte RFC 1928 reply bound to <c>0.0.0.0:0</c> (<c>ATYP = IPV4</c>),
        /// avoiding any local DNS resolution (zero DNS leaks, zero blocking, 100% RFC 1928 compliant).
        /// </summary>
        public static byte[] CreateReplyBytes(byte response)
        {
            return [Socks.VERSION, response, 0x00, SocksAddressType.IPV4, 0, 0, 0, 0, 0, 0];
        }

        public byte[] ToBytes()
        {
            byte[] remoteBytes = Remote.ToBytes();
            byte[] result = new byte[remoteBytes.Length + 3];

            result[0] = Version;
            result[1] = Response;
            result[2] = RSV;
            Buffer.BlockCopy(remoteBytes, 0, result, 3, remoteBytes.Length);
            return result;
        }

        /// <summary>
        /// Always returns an RFC 1928 reply with <c>BND.ADDR = 0.0.0.0</c>, <c>BND.PORT = 0</c> (<c>ATYP = IPV4</c>).
        /// </summary>
        public static Socks5Response FromRequest(Socks5Request? request, byte response, bool _ = false)
        {
            return new Socks5Response
            {
                Version = request?.Version ?? Socks.VERSION,
                Response = response,
                RSV = 0x00,
                Remote = ZeroIpv4Remote
            };
        }

        public static Socks5Response FromRequest(Socks5Request request, IPEndPoint boundEndPoint)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(boundEndPoint);

            var address = boundEndPoint.Address.IsIPv4MappedToIPv6
                ? boundEndPoint.Address.MapToIPv4()
                : boundEndPoint.Address;

            return new Socks5Response
            {
                Version = request.Version,
                Response = SocksResponse.SUCCESS,
                RSV = 0x00,
                Remote = new SocksRemote
                {
                    AddressType = address.AddressFamily == AddressFamily.InterNetworkV6
                        ? SocksAddressType.IPV6
                        : SocksAddressType.IPV4,
                    Address = AddressUtils.GetValidLocalIpAddress(boundEndPoint),
                    Port = (ushort)boundEndPoint.Port
                }
            };
        }
    }
}
