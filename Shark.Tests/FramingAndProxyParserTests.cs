using Shark.Client.Proxy.Http;
using Shark.Client.Proxy.Socks5;
using Shark.Client.Proxy.Socks5.Constants;
using Shark.Client.Proxy.Socks5.Utils;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class FramingAndProxyParserTests
    {
        [Fact]
        public void BlockData_WriteAndParseHeader_ValidatesMagicVersionTypeAndLength()
        {
            var block = new BlockData
            {
                Type = BlockType.DATA,
                Id = 1234,
                Flags = 9,
                BlockNumber = 77,
                Reserved = 5,
                Data = new byte[512]
            };

            Span<byte> header = stackalloc byte[BlockData.HEADER_SIZE];
            block.WriteHeader(header);

            Assert.True(BlockData.TryParseHeader(header, SharkDefaults.MaximumBlockLength, out var parsed));
            Assert.Equal(BlockData.MAGIC, parsed.Magic);
            Assert.Equal(BlockData.VERSION, parsed.Version);
            Assert.Equal(BlockType.DATA, parsed.Type);
            Assert.Equal(1234, parsed.Id);
            Assert.Equal(9, parsed.Flags);
            Assert.Equal(77, parsed.BlockNumber);
            Assert.Equal(5, parsed.Reserved);
            Assert.Equal(512, parsed.Length);

            // Enforce pre-auth / custom maxAllowedLength
            Assert.False(BlockData.TryParseHeader(header, 256, out _));

            // Bad version
            header[2] = 8;
            Assert.False(BlockData.TryParseHeader(header, SharkDefaults.MaximumBlockLength, out _));
            header[2] = 9;

            // Bad magic
            header[0] ^= 0xFF;
            Assert.False(BlockData.TryParseHeader(header, SharkDefaults.MaximumBlockLength, out _));
            header[0] ^= 0xFF;

            // Invalid type
            header[3] = BlockType.INVALID;
            Assert.False(BlockData.TryParseHeader(header, SharkDefaults.MaximumBlockLength, out _));
            header[3] = BlockType.DATA;

            // Negative length
            header[23] = 0x80;
            Assert.False(BlockData.TryParseHeader(header, SharkDefaults.MaximumBlockLength, out _));
        }

        [Fact]
        public async Task MuxStreamProtocol_RoundTripsConnectReplyAndUdpDatagrams()
        {
            var (client, server) = DuplexStream.CreatePair();

            var target = new HostData { Address = "example.com", Port = 443, Type = RemoteType.Tcp };
            await MuxStreamProtocol.WriteConnectRequestAsync(client, target);
            var decoded = await MuxStreamProtocol.ReadConnectRequestAsync(server);
            Assert.Equal("example.com", decoded.Address);
            Assert.Equal(443, decoded.Port);
            Assert.Equal(RemoteType.Tcp, decoded.Type);

            await MuxStreamProtocol.WriteConnectReplyAsync(server, MuxConnectStatus.Connected);
            Assert.Equal(MuxConnectStatus.Connected, await MuxStreamProtocol.ReadConnectReplyAsync(client));

            var udpPack = new UdpPackData
            {
                Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "8.8.8.8", Port = 53 },
                Data = new byte[4096]
            }.ToBytes();

            await MuxStreamProtocol.WriteUdpDatagramAsync(client, udpPack);
            byte[] recv = new byte[SharkDefaults.MaxUdpDatagramLength];
            int read = await MuxStreamProtocol.ReadUdpDatagramAsync(server, recv);
            Assert.Equal(udpPack.Length, read);
            Assert.Equal(udpPack, recv[..read]);

            client.CompleteWrite();
            Assert.Equal(0, await MuxStreamProtocol.ReadUdpDatagramAsync(server, recv));

            Assert.Equal(MuxConnectStatus.ConnectionRefused, MuxStreamProtocol.MapSocketErrorToStatus(SocketError.ConnectionRefused));
            Assert.Equal(MuxConnectStatus.TimedOut, MuxStreamProtocol.MapSocketErrorToStatus(SocketError.TimedOut));
        }

        [Fact]
        public void HttpProxyRequest_ParsesConnectIpv6AndPlainHttpSafelyAndBlocksSsrf()
        {
            // CONNECT IPv6
            var connectIpv6 = new HttpProxyRequest();
            Assert.True(connectIpv6.ParseFirstLine("CONNECT [::1]:443 HTTP/1.1"));
            Assert.True(connectIpv6.IsConnect);
            Assert.Equal("::1", connectIpv6.HostData.Address);
            Assert.Equal(443, connectIpv6.HostData.Port);

            // Reject origin-form / asterisk SSRF & bare IPv6
            Assert.False(new HttpProxyRequest().ParseFirstLine("GET /admin HTTP/1.1"));
            Assert.False(new HttpProxyRequest().ParseFirstLine("OPTIONS * HTTP/1.1"));
            Assert.False(new HttpProxyRequest().ParseFirstLine("CONNECT ::1 HTTP/1.1"));
            Assert.False(new HttpProxyRequest().ParseFirstLine("CONNECT example.com:0 HTTP/1.1"));

            // Plain HTTP: uppercase scheme, missing trailing slash, OWS-less headers, duplicate headers, Proxy-* stripping, Connection: close
            var plain = new HttpProxyRequest();
            Assert.True(plain.ParseFirstLine("GET HTTP://Example.COM:8080 HTTP/1.1"));
            Assert.Equal("example.com", plain.HostData.Address);
            Assert.Equal(8080, plain.HostData.Port);
            Assert.True(plain.ParseHeader("Accept:*/*"));
            Assert.True(plain.ParseHeader("Cookie: a=1"));
            Assert.True(plain.ParseHeader("Cookie: b=2"));
            Assert.True(plain.ParseHeader("Proxy-Authorization: Basic c2VjcmV0"));
            Assert.True(plain.ParseHeader("Proxy-Connection: keep-alive"));
            Assert.True(plain.ParseHeader("Connection: keep-alive"));

            string rewritten = Encoding.ASCII.GetString(plain.GenerateHttpHeader());
            Assert.StartsWith("GET / HTTP/1.1\r\n", rewritten, StringComparison.Ordinal);
            Assert.Contains("Accept: */*\r\n", rewritten, StringComparison.Ordinal);
            Assert.Contains("Cookie: a=1\r\n", rewritten, StringComparison.Ordinal);
            Assert.Contains("Cookie: b=2\r\n", rewritten, StringComparison.Ordinal);
            Assert.Contains("Connection: close\r\n", rewritten, StringComparison.Ordinal);
            Assert.DoesNotContain("Proxy-Authorization", rewritten, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Proxy-Connection", rewritten, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("keep-alive", rewritten, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Socks5Response_ReturnsStaticZeroIpv4ReplyWithoutDnsAndAddressUtilsNeverEmpty()
        {
            byte[] reply = Socks5Response.CreateReplyBytes(SocksResponse.SUCCESS);
            Assert.Equal(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, reply);

            var req = new Socks5Request();
            var fromReq = Socks5Response.FromRequest(req, SocksResponse.SUCCESS, true);
            Assert.Equal(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, fromReq.ToBytes());

            string ip = AddressUtils.GetValidLocalIpAddress(new IPEndPoint(IPAddress.Any, 1080));
            Assert.False(string.IsNullOrWhiteSpace(ip));
            Assert.True(IPAddress.TryParse(ip, out _));
        }
    }
}
