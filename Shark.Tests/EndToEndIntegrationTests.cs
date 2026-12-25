using Shark.Constants;
using Shark.Data;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class EndToEndIntegrationTests
    {
        [Fact]
        public async Task Tcp_Socks5Connect_MultiChunkAndHalfCloseFinDrain_ZeroTailTruncation()
        {
            byte[] trailer = Encoding.UTF8.GetBytes("::FIN-TRAILER-OK::");
            await using var echo = new TcpEchoServer(trailer);
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "none", crypto: "aes-256-gcm", keygen: "hkdf");

            byte[] payload = RandomNumberGenerator.GetBytes(128 * 1024);
            using var client = await OpenSocks5ConnectAsync(harness.ProxyEndPoint, echo.EndPoint);
            using var stream = client.GetStream();

            var readTask = ReadAllBytesAsync(stream);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            // Send TCP FIN (half-close) while still reading response + trailer!
            client.Client.Shutdown(SocketShutdown.Send);

            byte[] received = await readTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(payload.Length + trailer.Length, received.Length);
            Assert.True(received.AsSpan(0, payload.Length).SequenceEqual(payload));
            Assert.True(received.AsSpan(payload.Length).SequenceEqual(trailer));
        }

        [Fact]
        public async Task Tcp_SimpleAuth_ChaCha20_Scrypt_ZeroRttAndConcurrentStreams()
        {
            await using var echo = new TcpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "simple", crypto: "chacha20-poly1305", keygen: "scrypt");

            // 1st stream uses cold-start PSK 0-RTT; 2nd & 3rd multiplex over the established tunnel!
            var tasks = new Task[3];
            for (int i = 0; i < tasks.Length; i++)
            {
                int idx = i;
                tasks[i] = Task.Run(async () =>
                {
                    byte[] data = Encoding.UTF8.GetBytes($"shark-v9-chacha-scrypt-stream-{idx}-" + new string('X', 8192));
                    using var client = await OpenSocks5ConnectAsync(harness.ProxyEndPoint, echo.EndPoint);
                    using var stream = client.GetStream();
                    await stream.WriteAsync(data);
                    await stream.FlushAsync();
                    client.Client.Shutdown(SocketShutdown.Send);
                    byte[] echoed = await ReadAllBytesAsync(stream);
                    Assert.Equal(data, echoed);
                });
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
        }

        [Fact]
        public async Task Tcp_Socks5UdpAssociate_Echoes4096ByteDatagramAboveLegacyMtu()
        {
            await using var udpEcho = new UdpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "simple", crypto: "aes-256-gcm", keygen: "hkdf");

            await VerifySocks5UdpEchoAsync(harness.ProxyEndPoint, udpEcho.EndPoint, payloadSize: 4096);
        }

        [Fact]
        public async Task Tcp_HttpProxy_ConnectTunnelAndPlainHttpStripsProxyHeaders()
        {
            await using var tcpEcho = new TcpEchoServer();
            await using var httpOrigin = new HttpOriginTestServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Http", auth: "simple", crypto: "aes-256-gcm", keygen: "hkdf");

            // 1. HTTP CONNECT tunnel
            {
                using var client = new TcpClient();
                await client.ConnectAsync(harness.ProxyEndPoint);
                client.NoDelay = true;
                using var stream = client.GetStream();
                string connectReq = $"CONNECT 127.0.0.1:{tcpEcho.EndPoint.Port} HTTP/1.1\r\nHost: 127.0.0.1:{tcpEcho.EndPoint.Port}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(connectReq));
                string reply = await ReadHttpHeadersAsync(stream);
                Assert.StartsWith("HTTP/1.1 200", reply, StringComparison.Ordinal);

                byte[] msg = Encoding.UTF8.GetBytes("http-connect-tunnel-works");
                await stream.WriteAsync(msg);
                await stream.FlushAsync();
                client.Client.Shutdown(SocketShutdown.Send);
                byte[] echoed = await ReadAllBytesAsync(stream);
                Assert.Equal(msg, echoed);
            }

            // 2. Plain HTTP proxy request
            {
                using var client = new TcpClient();
                await client.ConnectAsync(harness.ProxyEndPoint);
                client.NoDelay = true;
                using var stream = client.GetStream();
                string getReq =
                    $"GET http://127.0.0.1:{httpOrigin.EndPoint.Port}/hello?x=1 HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{httpOrigin.EndPoint.Port}\r\n" +
                    $"Proxy-Authorization: Basic c2VjcmV0\r\n" +
                    $"Proxy-Connection: keep-alive\r\n" +
                    $"X-Test: ok\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(getReq));
                byte[] responseBytes = await ReadAllBytesAsync(stream).WaitAsync(TimeSpan.FromSeconds(10));
                string response = Encoding.UTF8.GetString(responseBytes);

                Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
                Assert.Contains("GET /hello?x=1 HTTP/1.1", response, StringComparison.Ordinal);
                Assert.Contains("X-Test: ok", response, StringComparison.Ordinal);
                Assert.Contains("Connection: close", response, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Proxy-Authorization", response, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Proxy-Connection", response, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task Tcp_SingleTargetConnectFailure_KeepsMultiplexedTunnelAlive()
        {
            await using var echo = new TcpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "none", maxPool: 1);

            // Establish a healthy stream first so tunnel #1 is initialized and active
            using var activeClient = await OpenSocks5ConnectAsync(harness.ProxyEndPoint, echo.EndPoint);
            using var activeStream = activeClient.GetStream();
            byte[] ping1 = Encoding.UTF8.GetBytes("still-alive-1");
            await activeStream.WriteAsync(ping1);
            byte[] pong1 = new byte[ping1.Length];
            await activeStream.ReadExactlyAsync(pong1);
            Assert.Equal(ping1, pong1);

            // Find an unused closed port that refuses connections immediately
            int closedPort;
            using (var tempListener = new TcpListener(IPAddress.Loopback, 0))
            {
                tempListener.Start();
                closedPort = ((IPEndPoint)tempListener.LocalEndpoint).Port;
            }

            // Request connection to closed port -> SOCKS5 returns non-zero error reply
            using (var failingClient = new TcpClient())
            {
                await failingClient.ConnectAsync(harness.ProxyEndPoint);
                using var failStream = failingClient.GetStream();
                await failStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                byte[] greetingReply = new byte[2];
                await failStream.ReadExactlyAsync(greetingReply);
                Assert.Equal(new byte[] { 0x05, 0x00 }, greetingReply);

                byte[] req = BuildSocks5Request(0x01, new IPEndPoint(IPAddress.Loopback, closedPort));
                await failStream.WriteAsync(req);
                byte[] rep = new byte[10];
                await failStream.ReadExactlyAsync(rep);
                Assert.Equal(0x05, rep[0]);
                Assert.NotEqual(0x00, rep[1]);
            }

            // Original multiplexed stream MUST STILL BE ALIVE on the same tunnel!
            byte[] ping2 = Encoding.UTF8.GetBytes("still-alive-after-connect-failed");
            await activeStream.WriteAsync(ping2);
            byte[] pong2 = new byte[ping2.Length];
            await activeStream.ReadExactlyAsync(pong2);
            Assert.Equal(ping2, pong2);
        }

        [Fact]
        public async Task Tcp_PreAuthOversizedFrameDos_IsRejectedCleanlyByServer()
        {
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "simple");

            using var rawClient = new TcpClient();
            await rawClient.ConnectAsync(harness.ServerEndPoint);
            using var stream = rawClient.GetStream();

            // Send 24-byte header claiming Length = 65536 (> 4096 PreAuthMaximumBlockLength!)
            byte[] fakeHeader = new byte[BlockData.HEADER_SIZE];
            new BlockData { Type = BlockType.CLIENT_HELLO, Id = 1 }.WriteHeader(fakeHeader, 65_536);
            await stream.WriteAsync(fakeHeader);
            await stream.FlushAsync();

            // Server MUST close connection immediately without reading 64 KB
            byte[] probe = new byte[16];
            int read = await stream.ReadAsync(probe).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, read);
        }

        [Fact]
        public async Task QuicPlugin_EndToEnd_Socks5TcpConcurrentAndHalfClose_WithSimpleAuthZeroRtt()
        {
            byte[] trailer = Encoding.UTF8.GetBytes("::QUIC-FIN-OK::");
            await using var echo = new TcpEchoServer(trailer);
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "quic", proxyProtocol: "Socks5", auth: "simple", crypto: "aes-256-gcm", keygen: "hkdf");

            var tasks = new Task[4];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(async () =>
                {
                    byte[] payload = RandomNumberGenerator.GetBytes(64 * 1024);
                    using var client = await OpenSocks5ConnectAsync(harness.ProxyEndPoint, echo.EndPoint);
                    using var stream = client.GetStream();

                    var readTask = ReadAllBytesAsync(stream);
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                    client.Client.Shutdown(SocketShutdown.Send);

                    byte[] received = await readTask.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Equal(payload.Length + trailer.Length, received.Length);
                    Assert.True(received.AsSpan(0, payload.Length).SequenceEqual(payload));
                    Assert.True(received.AsSpan(payload.Length).SequenceEqual(trailer));
                });
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
        }

        [Fact]
        public async Task QuicPlugin_EndToEnd_Socks5UdpAssociate_4096ByteEcho()
        {
            await using var udpEcho = new UdpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "quic", proxyProtocol: "Socks5", auth: "simple", crypto: "aes-256-gcm", keygen: "hkdf");

            await VerifySocks5UdpEchoAsync(harness.ProxyEndPoint, udpEcho.EndPoint, payloadSize: 4096);
        }

        [Fact]
        public async Task QuicPlugin_EndToEnd_HttpConnectTunnel()
        {
            await using var tcpEcho = new TcpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "quic", proxyProtocol: "Http", auth: "simple", crypto: "aes-256-gcm", keygen: "hkdf");

            using var client = new TcpClient();
            await client.ConnectAsync(harness.ProxyEndPoint);
            client.NoDelay = true;
            using var stream = client.GetStream();

            string connectReq = $"CONNECT 127.0.0.1:{tcpEcho.EndPoint.Port} HTTP/1.1\r\nHost: 127.0.0.1:{tcpEcho.EndPoint.Port}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(connectReq));
            string reply = await ReadHttpHeadersAsync(stream);
            Assert.StartsWith("HTTP/1.1 200", reply, StringComparison.Ordinal);

            byte[] payload = RandomNumberGenerator.GetBytes(32 * 1024);
            var readTask = ReadAllBytesAsync(stream);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            client.Client.Shutdown(SocketShutdown.Send);

            byte[] echoed = await readTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(payload, echoed);
        }

        private static async Task<TcpClient> OpenSocks5ConnectAsync(IPEndPoint proxyEndPoint, IPEndPoint targetEndPoint)
        {
            var client = new TcpClient();
            await client.ConnectAsync(proxyEndPoint);
            client.NoDelay = true;
            var stream = client.GetStream();

            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            byte[] methodReply = new byte[2];
            await stream.ReadExactlyAsync(methodReply);
            Assert.Equal(new byte[] { 0x05, 0x00 }, methodReply);

            byte[] request = BuildSocks5Request(0x01, targetEndPoint);
            await stream.WriteAsync(request);

            byte[] reply = new byte[10];
            await stream.ReadExactlyAsync(reply);
            Assert.Equal(0x05, reply[0]);
            Assert.Equal(0x00, reply[1]);
            Assert.Equal(0x01, reply[3]); // 0.0.0.0:0 IPv4 BND reply
            return client;
        }

        private static async Task VerifySocks5UdpEchoAsync(IPEndPoint proxyEndPoint, IPEndPoint udpEchoEndPoint, int payloadSize)
        {
            using var tcpControl = new TcpClient();
            await tcpControl.ConnectAsync(proxyEndPoint);
            tcpControl.NoDelay = true;
            using var controlStream = tcpControl.GetStream();

            await controlStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            byte[] methodReply = new byte[2];
            await controlStream.ReadExactlyAsync(methodReply);
            Assert.Equal(new byte[] { 0x05, 0x00 }, methodReply);

            byte[] assocReq = BuildSocks5Request(0x03, new IPEndPoint(IPAddress.Any, 0));
            await controlStream.WriteAsync(assocReq);

            byte[] hdr = new byte[4];
            await controlStream.ReadExactlyAsync(hdr);
            Assert.Equal(0x05, hdr[0]);
            Assert.Equal(0x00, hdr[1]);

            int addrLen = hdr[3] == 0x01 ? 4 : hdr[3] == 0x04 ? 16 : throw new InvalidOperationException($"Unexpected ATYP {hdr[3]}");
            byte[] addrAndPort = new byte[addrLen + 2];
            await controlStream.ReadExactlyAsync(addrAndPort);
            var relayIp = new IPAddress(addrAndPort.AsSpan(0, addrLen));
            if (relayIp.Equals(IPAddress.Any)) relayIp = IPAddress.Loopback;
            if (relayIp.Equals(IPAddress.IPv6Any)) relayIp = IPAddress.IPv6Loopback;
            ushort relayPort = BinaryPrimitives.ReadUInt16BigEndian(addrAndPort.AsSpan(addrLen, 2));
            var relayEp = new IPEndPoint(relayIp, relayPort);

            using var udpSocket = new Socket(relayEp.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            udpSocket.Bind(new IPEndPoint(relayEp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));

            byte[] payload = RandomNumberGenerator.GetBytes(payloadSize);
            var udpPack = new UdpPackData
            {
                Remote = new SocksRemote
                {
                    AddressType = SocksRemoteType.IPV4,
                    Address = udpEchoEndPoint.Address.ToString(),
                    Port = (ushort)udpEchoEndPoint.Port
                },
                Data = payload
            };
            byte[] packBytes = udpPack.ToBytes();
            byte[] socksDatagram = new byte[3 + packBytes.Length];
            packBytes.CopyTo(socksDatagram, 3);

            await udpSocket.SendToAsync(socksDatagram, SocketFlags.None, relayEp);

            byte[] recvBuf = new byte[65_535];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var res = await udpSocket.ReceiveFromAsync(recvBuf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            Assert.True(res.ReceivedBytes > 3);
            Assert.Equal(0, recvBuf[0]);
            Assert.Equal(0, recvBuf[1]);
            Assert.Equal(0, recvBuf[2]);
            var parsed = UdpPackData.Parse(recvBuf.AsMemory(3, res.ReceivedBytes - 3));
            Assert.True(parsed.Data.Span.SequenceEqual(payload));
        }

        private static byte[] BuildSocks5Request(byte cmd, IPEndPoint target)
        {
            byte[] ipBytes = target.Address.GetAddressBytes();
            byte[] req = new byte[4 + ipBytes.Length + 2];
            req[0] = 0x05;
            req[1] = cmd;
            req[2] = 0x00;
            req[3] = target.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
            ipBytes.CopyTo(req, 4);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4 + ipBytes.Length, 2), (ushort)target.Port);
            return req;
        }

        private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
        {
            using var ms = new MemoryStream();
            byte[] buf = new byte[32 * 1024];
            while (true)
            {
                int n = await stream.ReadAsync(buf);
                if (n == 0) break;
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }

        private static async Task<string> ReadHttpHeadersAsync(Stream stream)
        {
            using var ms = new MemoryStream();
            byte[] one = new byte[1];
            while (ms.Length < 16384)
            {
                int n = await stream.ReadAsync(one);
                if (n == 0) break;
                ms.WriteByte(one[0]);
                string s = Encoding.ASCII.GetString(ms.ToArray());
                if (s.EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    return s;
                }
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }
    }
}
