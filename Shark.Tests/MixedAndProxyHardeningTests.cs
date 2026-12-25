using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.Client.Proxy;
using Shark.Client.Proxy.Http;
using Shark.Client.Proxy.Socks5;
using Shark.Constants;
using Shark.Data;
using Shark.Plugins.Configuration;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class MixedAndProxyHardeningTests
    {
        // =========================================================================
        // 1. Config Schema (#34): protocol: Mixed + scalar/array client:port
        // =========================================================================

        [Fact]
        public void ClientConfig_MixedSinglePort_ExpandsPlusOnePlusTwo_AndRejectsOverflow()
        {
            // Scalar port: 1080 -> [1080 (Mixed), 1081 (Socks5), 1082 (Http)]
            var scalarCfg = BuildYamlConfig("""
                client:
                  host: 127.0.0.1
                  port: 1080
                  protocol: Mixed
                """);
            var scalarEndpoints = Shark.Client.Program.ParseClientEndpoints(scalarCfg);
            Assert.Equal(3, scalarEndpoints.Count);
            Assert.Equal((1080, ProxyProtocol.Mixed), (scalarEndpoints[0].EndPoint.Port, scalarEndpoints[0].Protocol));
            Assert.Equal((1081, ProxyProtocol.Socks5), (scalarEndpoints[1].EndPoint.Port, scalarEndpoints[1].Protocol));
            Assert.Equal((1082, ProxyProtocol.Http), (scalarEndpoints[2].EndPoint.Port, scalarEndpoints[2].Protocol));

            // Omitted port under case-insensitive protocol: mixed defaults to 1080/1081/1082
            var omittedCfg = BuildYamlConfig("""
                client:
                  protocol: mixed
                """);
            var omittedEndpoints = Shark.Client.Program.ParseClientEndpoints(omittedCfg);
            Assert.Equal(3, omittedEndpoints.Count);
            Assert.Equal(1080, omittedEndpoints[0].EndPoint.Port);
            Assert.Equal(1081, omittedEndpoints[1].EndPoint.Port);
            Assert.Equal(1082, omittedEndpoints[2].EndPoint.Port);

            // 1-element array [2000] expands identically to 2000/2001/2002
            var oneElemCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: [2000]
                """);
            var oneElemEndpoints = Shark.Client.Program.ParseClientEndpoints(oneElemCfg);
            Assert.Equal(3, oneElemEndpoints.Count);
            Assert.Equal((2000, ProxyProtocol.Mixed), (oneElemEndpoints[0].EndPoint.Port, oneElemEndpoints[0].Protocol));
            Assert.Equal((2001, ProxyProtocol.Socks5), (oneElemEndpoints[1].EndPoint.Port, oneElemEndpoints[1].Protocol));
            Assert.Equal((2002, ProxyProtocol.Http), (oneElemEndpoints[2].EndPoint.Port, oneElemEndpoints[2].Protocol));

            // Special ephemeral port 0 -> [0 (Mixed), 0 (Socks5), 0 (Http)]
            var ephemeralCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: 0
                """);
            var ephEndpoints = Shark.Client.Program.ParseClientEndpoints(ephemeralCfg);
            Assert.Equal(3, ephEndpoints.Count);
            Assert.All(ephEndpoints, e => Assert.Equal(0, e.EndPoint.Port));
            Assert.Equal(ProxyProtocol.Mixed, ephEndpoints[0].Protocol);
            Assert.Equal(ProxyProtocol.Socks5, ephEndpoints[1].Protocol);
            Assert.Equal(ProxyProtocol.Http, ephEndpoints[2].Protocol);

            // Overflow > 65533 rejected
            var overflowCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: 65534
                """);
            Assert.Throws<InvalidOperationException>(() => Shark.Client.Program.ParseClientEndpoints(overflowCfg));

            // Boundary 65533 accepted (65533/65534/65535)
            var boundaryCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: 65533
                """);
            var boundaryEndpoints = Shark.Client.Program.ParseClientEndpoints(boundaryCfg);
            Assert.Equal(65535, boundaryEndpoints[2].EndPoint.Port);
        }

        [Fact]
        public void ClientConfig_MixedArrayPorts_SupportsNullSkipSlots_AndFailsClosedOnErrors()
        {
            // Full 3-element array [mixed, socks5, http]
            var fullArrayCfg = BuildYamlConfig("""
                client:
                  host: 127.0.0.1
                  protocol: Mixed
                  port: [1080, 1081, 8080]
                """);
            var full = Shark.Client.Program.ParseClientEndpoints(fullArrayCfg);
            Assert.Equal(3, full.Count);
            Assert.Equal((1080, ProxyProtocol.Mixed), (full[0].EndPoint.Port, full[0].Protocol));
            Assert.Equal((1081, ProxyProtocol.Socks5), (full[1].EndPoint.Port, full[1].Protocol));
            Assert.Equal((8080, ProxyProtocol.Http), (full[2].EndPoint.Port, full[2].Protocol));

            // Partial array with null (~) slot skipping Socks5
            var skippedCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: [1080, ~, 8080]
                """);
            var skipped = Shark.Client.Program.ParseClientEndpoints(skippedCfg);
            Assert.Equal(2, skipped.Count);
            Assert.Equal((1080, ProxyProtocol.Mixed), (skipped[0].EndPoint.Port, skipped[0].Protocol));
            Assert.Equal((8080, ProxyProtocol.Http), (skipped[1].EndPoint.Port, skipped[1].Protocol));

            // Duplicate non-zero ports fail closed in ConfigureServices
            var duplicateCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: [1080, 1080, 8080]
                """);
            Assert.Throws<InvalidOperationException>(() =>
                Shark.Client.Program.ConfigureServices(new ServiceCollection(), duplicateCfg, registerHostedService: false));

            // >3 elements rejected
            var tooManyCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: [1080, 1081, 8080, 9090]
                """);
            Assert.Throws<InvalidOperationException>(() => Shark.Client.Program.ParseClientEndpoints(tooManyCfg));

            // All null slots rejected
            var allNullCfg = BuildYamlConfig("""
                client:
                  protocol: Mixed
                  port: [~, ~, ~]
                """);
            Assert.Throws<InvalidOperationException>(() => Shark.Client.Program.ParseClientEndpoints(allNullCfg));

            // Array port disallowed when protocol != Mixed (Socks5 & Http)
            var socksArrayCfg = BuildYamlConfig("""
                client:
                  protocol: Socks5
                  port: [1080, 1081]
                """);
            var exSocks = Assert.Throws<InvalidOperationException>(() => Shark.Client.Program.ParseClientEndpoints(socksArrayCfg));
            Assert.Contains("only supported when 'client:protocol' is 'Mixed'", exSocks.Message, StringComparison.Ordinal);

            var httpArrayCfg = BuildYamlConfig("""
                client:
                  protocol: Http
                  port: [8080, 8081]
                """);
            Assert.Throws<InvalidOperationException>(() => Shark.Client.Program.ParseClientEndpoints(httpArrayCfg));

            // Wildcard overlap validation on ProxyEndpointsOptions
            var overlap = new ProxyEndpointsOptions
            {
                Endpoints =
                [
                    new ProxyEndpointRegistration { EndPoint = new IPEndPoint(IPAddress.IPv6Any, 1080), Protocol = ProxyProtocol.Mixed },
                    new ProxyEndpointRegistration { EndPoint = new IPEndPoint(IPAddress.Loopback, 1080), Protocol = ProxyProtocol.Http }
                ]
            };
            Assert.True(overlap.ValidateResult().Failed);
        }

        // =========================================================================
        // 2. Unit Tests for HTTP & SOCKS5 Audit Fixes ([B-01]–[B-05])
        // =========================================================================

        [Fact]
        public void HttpProxyRequest_Rfc9110And9112_RejectsSmugglingCtlInjectionAndCanonicalizesHeaders()
        {
            // CL.TE smuggling rejected
            var clTe = new HttpProxyRequest();
            Assert.True(clTe.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.True(clTe.ParseHeader("Content-Length: 5"));
            Assert.False(clTe.ParseHeader("Transfer-Encoding: chunked"));

            // TE.CL smuggling rejected
            var teCl = new HttpProxyRequest();
            Assert.True(teCl.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.True(teCl.ParseHeader("Transfer-Encoding: chunked"));
            Assert.False(teCl.ParseHeader("Content-Length: 5"));

            // Conflicting Content-Length rejected
            var conflictCl = new HttpProxyRequest();
            Assert.True(conflictCl.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.True(conflictCl.ParseHeader("Content-Length: 5"));
            Assert.False(conflictCl.ParseHeader("Content-Length: 10"));

            // Transfer-Encoding on HTTP/1.0 rejected
            var te10 = new HttpProxyRequest();
            Assert.True(te10.ParseFirstLine("POST http://example.com/upload HTTP/1.0"));
            Assert.False(te10.ParseHeader("Transfer-Encoding: chunked"));

            // Non-final chunked rejected
            var nonFinalChunked = new HttpProxyRequest();
            Assert.True(nonFinalChunked.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.False(nonFinalChunked.ParseHeader("Transfer-Encoding: chunked, gzip"));

            // Non-chunked TE fails FinalizeHeaders()
            var gzipOnlyTe = new HttpProxyRequest();
            Assert.True(gzipOnlyTe.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.True(gzipOnlyTe.ParseHeader("Transfer-Encoding: gzip"));
            Assert.False(gzipOnlyTe.FinalizeHeaders());

            // Valid gzip, chunked passes FinalizeHeaders()
            var validChunked = new HttpProxyRequest();
            Assert.True(validChunked.ParseFirstLine("POST http://example.com/upload HTTP/1.1"));
            Assert.True(validChunked.ParseHeader("Transfer-Encoding: gzip, chunked"));
            Assert.True(validChunked.FinalizeHeaders());
            Assert.Equal(HttpBodyFraming.Chunked, validChunked.BodyFraming);

            // Interior CR / LF / NUL / DEL header injection rejected
            var crInject = new HttpProxyRequest();
            Assert.True(crInject.ParseFirstLine("GET http://example.com/ HTTP/1.1"));
            Assert.False(crInject.ParseHeader("X-Evil: foo\rbar"));
            Assert.False(crInject.ParseHeader("X-Evil: foo\0bar"));
            Assert.False(crInject.ParseHeader("X-Evil: foo\u007Fbar"));

            // Host canonicalization + Connection-nominated hop-by-hop stripping + Proxy-Status/TE:trailers preservation
            var req = new HttpProxyRequest();
            Assert.True(req.ParseFirstLine("GET http://example.com:8080/test HTTP/1.1"));
            Assert.True(req.ParseHeader("Host: spoofed.attacker.invalid"));
            Assert.True(req.ParseHeader("Connection: keep-alive, X-Custom-Hop"));
            Assert.True(req.ParseHeader("X-Custom-Hop: secret-hop-value"));
            Assert.True(req.ParseHeader("Proxy-Authorization: Basic dXNlcjpwYXNz"));
            Assert.True(req.ParseHeader("Proxy-Status: example-proxy; next-hop=origin"));
            Assert.True(req.ParseHeader("TE: trailers"));
            Assert.True(req.ParseHeader("Upgrade: websocket"));
            Assert.True(req.FinalizeHeaders());

            string wire = Encoding.ASCII.GetString(req.GenerateHttpHeader());
            Assert.Contains("Host: example.com:8080\r\n", wire, StringComparison.Ordinal);
            Assert.DoesNotContain("spoofed.attacker.invalid", wire, StringComparison.Ordinal);
            Assert.DoesNotContain("X-Custom-Hop", wire, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Proxy-Authorization", wire, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Upgrade:", wire, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Proxy-Status: example-proxy; next-hop=origin\r\n", wire, StringComparison.Ordinal);
            Assert.Contains("TE: trailers\r\n", wire, StringComparison.Ordinal);
            Assert.Contains("Connection: close\r\n", wire, StringComparison.Ordinal);
        }

        [Fact]
        public void Socks5UdpRelayRequest_DropsFragNonZero_ZeroPort_AndOversizedDatagramsLocally()
        {
            var validPack = new UdpPackData
            {
                Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "127.0.0.1", Port = 5353 },
                Data = new byte[64]
            }.ToBytes();

            // Valid packet
            byte[] ok = new byte[3 + validPack.Length];
            validPack.CopyTo(ok, 3);
            Assert.True(Socks5UdpRelayRequest.TryGetRelayData(ok, out var extracted));
            Assert.Equal(validPack.Length, extracted.Length);

            // FRAG != 0 dropped
            byte[] fragged = (byte[])ok.Clone();
            fragged[2] = 0x01;
            Assert.False(Socks5UdpRelayRequest.TryGetRelayData(fragged, out _));

            // RSV != 0 dropped
            byte[] badRsv = (byte[])ok.Clone();
            badRsv[0] = 0x01;
            Assert.False(Socks5UdpRelayRequest.TryGetRelayData(badRsv, out _));

            // Port == 0 dropped
            var zeroPortPack = new UdpPackData
            {
                Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "127.0.0.1", Port = 0 },
                Data = new byte[16]
            }.ToBytes();
            byte[] zeroPort = new byte[3 + zeroPortPack.Length];
            zeroPortPack.CopyTo(zeroPort, 3);
            Assert.False(Socks5UdpRelayRequest.TryGetRelayData(zeroPort, out _));

            // Oversized (> SharkDefaults.MaxUdpDatagramLength = 65,535) dropped cleanly
            var oversizedPack = new UdpPackData
            {
                Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "127.0.0.1", Port = 53 },
                Data = new byte[SharkDefaults.MaxUdpDatagramLength] // total = 7 + 65535 > 65535
            }.ToBytes();
            byte[] oversized = new byte[3 + oversizedPack.Length];
            oversizedPack.CopyTo(oversized, 3);
            Assert.False(Socks5UdpRelayRequest.TryGetRelayData(oversized, out _));
        }

        // =========================================================================
        // 3. End-to-End Integration: Mixed Port, All Protocols, Pipelining, Keep-Alive,
        //    UDP Security & Simultaneous Multi-Port Shared Pool (TCP & QUIC)
        // =========================================================================

        [Fact]
        public async Task MixedPort_ServesSocks5Tcp_Socks5Udp_HttpConnect_PlainHttpPostChunked_AndRejectsGarbage()
        {
            await using var tcpEcho = new TcpEchoServer();
            await using var httpOrigin = new HttpOriginTestServer();
            await using var udpEcho = new UdpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp",
                proxyProtocol: "Mixed",
                auth: "simple",
                maxPool: 1);

            Assert.Equal(3, harness.BoundProxyEndpoints.Count);
            IPEndPoint mixedEp = harness.BoundProxyEndpoints.Single(e => e.Protocol == ProxyProtocol.Mixed).EndPoint;

            // (a) SOCKS5 TCP CONNECT on Mixed port (with pipelined initial bytes + half-close)
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                c.NoDelay = true;
                using var s = c.GetStream();

                await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                byte[] mRep = new byte[2];
                await s.ReadExactlyAsync(mRep);
                Assert.Equal(new byte[] { 0x05, 0x00 }, mRep);

                // Pipeline CONNECT request + first application bytes together!
                byte[] req = BuildSocks5Request(0x01, tcpEcho.EndPoint);
                byte[] appData = Encoding.UTF8.GetBytes("pipelined-socks5-on-mixed-port!");
                byte[] combined = new byte[req.Length + appData.Length];
                req.CopyTo(combined, 0);
                appData.CopyTo(combined, req.Length);
                await s.WriteAsync(combined);
                await s.FlushAsync();
                c.Client.Shutdown(SocketShutdown.Send);

                byte[] connectRep = new byte[10];
                await s.ReadExactlyAsync(connectRep);
                Assert.Equal(0x00, connectRep[1]);
                byte[] echoed = await ReadAllBytesAsync(s).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(appData, echoed);
            }

            // (b) SOCKS5 UDP ASSOCIATE on Mixed port (4096B echo)
            await VerifySocks5UdpEchoAsync(mixedEp, udpEcho.EndPoint, payloadSize: 4096);

            // (c) HTTP CONNECT on Mixed port with pipelined initial payload
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                c.NoDelay = true;
                using var s = c.GetStream();

                string connect = $"CONNECT 127.0.0.1:{tcpEcho.EndPoint.Port} HTTP/1.1\r\nHost: 127.0.0.1:{tcpEcho.EndPoint.Port}\r\n\r\n";
                byte[] initialData = Encoding.UTF8.GetBytes("pipelined-connect-client-hello");
                byte[] combined = [.. Encoding.ASCII.GetBytes(connect), .. initialData];
                await s.WriteAsync(combined);
                await s.FlushAsync();
                c.Client.Shutdown(SocketShutdown.Send);

                string reply = await ReadHttpHeadersAsync(s);
                Assert.StartsWith("HTTP/1.1 200 Connection Established", reply, StringComparison.Ordinal);
                byte[] echoed = await ReadAllBytesAsync(s).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(initialData, echoed);
            }

            // (d) Plain HTTP POST with Content-Length + pipelined 2nd request (must NOT leak Proxy-Authorization & must NOT hang keep-alive!)
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                c.NoDelay = true;
                using var s = c.GetStream();

                const string postBody = "exact-body-12345";
                string req1 =
                    $"POST http://127.0.0.1:{httpOrigin.EndPoint.Port}/submit HTTP/1.1\r\n" +
                    $"Host: spoofed.invalid\r\n" +
                    $"Content-Length: {postBody.Length}\r\n" +
                    $"Proxy-Authorization: Basic c2VjcmV0MQ==\r\n" +
                    $"Connection: keep-alive, X-Secret-Hop\r\n" +
                    $"X-Secret-Hop: do-not-forward\r\n\r\n" +
                    postBody;
                string pipelinedReq2 =
                    $"GET http://other-origin.invalid/admin HTTP/1.1\r\n" +
                    $"Host: other-origin.invalid\r\n" +
                    $"Proxy-Authorization: Basic UElQRUxJTkVfTEVBSw==\r\n\r\n";

                // Keep write-half OPEN (standard HTTP/1.1 keep-alive client behavior!)
                await s.WriteAsync(Encoding.ASCII.GetBytes(req1 + pipelinedReq2));
                await s.FlushAsync();

                byte[] respBytes = await ReadAllBytesAsync(s).WaitAsync(TimeSpan.FromSeconds(10));
                string resp = Encoding.UTF8.GetString(respBytes);

                Assert.StartsWith("HTTP/1.1 200 OK", resp, StringComparison.Ordinal);
                Assert.Contains($"Host: 127.0.0.1:{httpOrigin.EndPoint.Port}", resp, StringComparison.Ordinal);
                Assert.Contains(postBody, resp, StringComparison.Ordinal);
                Assert.DoesNotContain("spoofed.invalid", resp, StringComparison.Ordinal);
                Assert.DoesNotContain("X-Secret-Hop", resp, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("do-not-forward", resp, StringComparison.Ordinal);
                Assert.DoesNotContain("other-origin.invalid", resp, StringComparison.Ordinal);
                Assert.DoesNotContain("UElQRUxJTkVfTEVBSw", resp, StringComparison.Ordinal);
            }

            // (e) Plain HTTP POST with Transfer-Encoding: chunked (write-half kept open, no keep-alive hang!)
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                c.NoDelay = true;
                using var s = c.GetStream();

                string chunkedReq =
                    $"POST http://127.0.0.1:{httpOrigin.EndPoint.Port}/chunked HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{httpOrigin.EndPoint.Port}\r\n" +
                    $"Transfer-Encoding: chunked\r\n\r\n" +
                    "5\r\nHello\r\n" +
                    "7\r\n World!\r\n" +
                    "0\r\n\r\n";

                await s.WriteAsync(Encoding.ASCII.GetBytes(chunkedReq));
                await s.FlushAsync();

                byte[] respBytes = await ReadAllBytesAsync(s).WaitAsync(TimeSpan.FromSeconds(10));
                string resp = Encoding.UTF8.GetString(respBytes);
                Assert.StartsWith("HTTP/1.1 200 OK", resp, StringComparison.Ordinal);
                Assert.Contains("5\r\nHello\r\n7\r\n World!\r\n0\r\n\r\n", resp, StringComparison.Ordinal);
            }

            // (f) Unsupported first byte (0x04 SOCKS4 / 0x16 raw TLS) rejected cleanly on Mixed port
            foreach (byte unsupported in new byte[] { 0x04, 0x16 })
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                using var s = c.GetStream();
                await s.WriteAsync(new byte[] { unsupported, 0x01, 0x00, 0x50 });
                await s.FlushAsync();
                byte[] probe = new byte[16];
                int n = await s.ReadAsync(probe).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, n);
            }

            // (g) HTTP 400 Bad Request reply includes Content-Length: 0 and Connection: close without RST loss
            {
                using var c = new TcpClient();
                await c.ConnectAsync(mixedEp);
                using var s = c.GetStream();
                await s.WriteAsync(Encoding.ASCII.GetBytes("GET /relative-ssrf HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\nextra-trailing-bytes"));
                await s.FlushAsync();
                string errReply = Encoding.ASCII.GetString(await ReadAllBytesAsync(s).WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.StartsWith("HTTP/1.1 400 Bad Request", errReply, StringComparison.Ordinal);
                Assert.Contains("Content-Length: 0\r\n", errReply, StringComparison.Ordinal);
                Assert.Contains("Connection: close\r\n", errReply, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData("tcp")]
        [InlineData("quic")]
        public async Task Mixed_SimultaneousThreePorts_ShareSingleUpstreamTunnelPool(string transport)
        {
            await using var tcpEcho = new TcpEchoServer();
            await using var httpOrigin = new HttpOriginTestServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: transport,
                proxyProtocol: "Mixed",
                auth: "simple",
                maxPool: 1);

            Assert.Equal(3, harness.BoundProxyEndpoints.Count);
            var mixedEp = harness.BoundProxyEndpoints.Single(e => e.Protocol == ProxyProtocol.Mixed).EndPoint;
            var socksEp = harness.BoundProxyEndpoints.Single(e => e.Protocol == ProxyProtocol.Socks5).EndPoint;
            var httpEp = harness.BoundProxyEndpoints.Single(e => e.Protocol == ProxyProtocol.Http).EndPoint;

            // All 3 endpoints must have distinct ports
            Assert.Equal(3, new[] { mixedEp.Port, socksEp.Port, httpEp.Port }.Distinct().Count());

            // Drive all 3 ports concurrently through the single shared upstream tunnel (maxPool = 1)
            Task tSocksPort = VerifySocks5TcpEchoAsync(socksEp, tcpEcho.EndPoint, $"dedicated-socks5-{transport}");
            Task tHttpPort = VerifyHttpConnectEchoAsync(httpEp, tcpEcho.EndPoint, $"dedicated-http-{transport}");
            Task tMixedSocks = VerifySocks5TcpEchoAsync(mixedEp, tcpEcho.EndPoint, $"mixed-socks5-{transport}");
            Task tMixedHttp = VerifyPlainHttpGetAsync(mixedEp, httpOrigin.EndPoint, $"/mixed-{transport}");

            await Task.WhenAll(tSocksPort, tHttpPort, tMixedSocks, tMixedHttp).WaitAsync(TimeSpan.FromSeconds(20));

            // Prove all 3 listeners genuinely shared ONE single upstream Shark tunnel!
            Assert.Single(harness.SharkServer.Clients);
        }

        [Fact]
        public async Task Socks5_UdpAssociate_EnforcesLoopbackAndAuthorizedPeer_DropsFrag_AndHandlesProtocolEdgeCases()
        {
            await using var udpEcho = new UdpEchoServer();
            await using var harness = await EndToEndTunnelHarness.StartAsync(
                transport: "tcp", proxyProtocol: "Socks5", auth: "none");

            // 1. NMETHODS == 0 -> immediate [0x05, 0xFF] without hang
            {
                using var c = new TcpClient();
                await c.ConnectAsync(harness.ProxyEndPoint);
                using var s = c.GetStream();
                await s.WriteAsync(new byte[] { 0x05, 0x00 });
                byte[] rep = new byte[2];
                await s.ReadExactlyAsync(rep).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(new byte[] { 0x05, 0xFF }, rep);
            }

            // 2. Unknown ATYP (0x09) -> RFC 1928 0x08 (Address type not supported)
            {
                using var c = new TcpClient();
                await c.ConnectAsync(harness.ProxyEndPoint);
                using var s = c.GetStream();
                await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                byte[] mRep = new byte[2];
                await s.ReadExactlyAsync(mRep);
                await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x09, 0x01, 0x02, 0x03, 0x04, 0x00, 0x50 });
                byte[] rep = new byte[10];
                await s.ReadExactlyAsync(rep).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0x05, rep[0]);
                Assert.Equal(0x08, rep[1]);
            }

            // 3. Control char in CONNECT DOMAIN -> rejected with error reply
            {
                using var c = new TcpClient();
                await c.ConnectAsync(harness.ProxyEndPoint);
                using var s = c.GetStream();
                await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                byte[] mRep = new byte[2];
                await s.ReadExactlyAsync(mRep);
                byte[] badDomain = Encoding.ASCII.GetBytes("bad\rhost.com");
                byte[] req = [0x05, 0x01, 0x00, 0x03, (byte)badDomain.Length, .. badDomain, 0x00, 0x50];
                await s.WriteAsync(req);
                byte[] rep = new byte[10];
                await s.ReadExactlyAsync(rep).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0x05, rep[0]);
                Assert.NotEqual(0x00, rep[1]);
            }

            // 4. UDP ASSOCIATE: loopback bind + explicit DST.PORT peer enforcement + FRAG!=0 drop without closing association
            {
                using var authorizedUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                authorizedUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var authEp = (IPEndPoint)authorizedUdp.LocalEndPoint!;

                using var rogueUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                rogueUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));

                using var tcpControl = new TcpClient();
                await tcpControl.ConnectAsync(harness.ProxyEndPoint);
                using var controlStream = tcpControl.GetStream();
                await controlStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                byte[] mRep = new byte[2];
                await controlStream.ReadExactlyAsync(mRep);

                // Bind UDP ASSOCIATE explicitly to authorizedUdp's loopback IP + port
                byte[] assocReq = BuildSocks5Request(0x03, authEp);
                await controlStream.WriteAsync(assocReq);
                byte[] rep = new byte[10];
                await controlStream.ReadExactlyAsync(rep);
                Assert.Equal(0x00, rep[1]);
                Assert.Equal(0x01, rep[3]);
                var relayIp = new IPAddress(rep.AsSpan(4, 4));
                Assert.Equal(IPAddress.Loopback, relayIp); // Must bind on loopback, NOT LAN NIC!
                ushort relayPort = BinaryPrimitives.ReadUInt16BigEndian(rep.AsSpan(8, 2));
                var relayEp = new IPEndPoint(relayIp, relayPort);

                byte[] validPayload = RandomNumberGenerator.GetBytes(2048);
                byte[] packBytes = new UdpPackData
                {
                    Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "127.0.0.1", Port = (ushort)udpEcho.EndPoint.Port },
                    Data = validPayload
                }.ToBytes();

                // (i) Rogue UDP sender (wrong port) -> must be ignored!
                byte[] rogueDatagram = new byte[3 + packBytes.Length];
                packBytes.CopyTo(rogueDatagram, 3);
                await rogueUdp.SendToAsync(rogueDatagram, SocketFlags.None, relayEp);

                using (var rogueWait = new CancellationTokenSource(150))
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await rogueUdp.ReceiveFromAsync(new byte[4096], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), rogueWait.Token));
                }

                // (ii) FRAG = 0x01 from authorized sender -> must be dropped without killing association!
                byte[] fragDatagram = (byte[])rogueDatagram.Clone();
                fragDatagram[2] = 0x01;
                await authorizedUdp.SendToAsync(fragDatagram, SocketFlags.None, relayEp);

                // (iii) Valid datagram from authorized sender -> echoed cleanly!
                await authorizedUdp.SendToAsync(rogueDatagram, SocketFlags.None, relayEp);
                byte[] recvBuf = new byte[65_535];
                using var recvCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var res = await authorizedUdp.ReceiveFromAsync(recvBuf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), recvCts.Token);
                var parsed = UdpPackData.Parse(recvBuf.AsMemory(3, res.ReceivedBytes - 3));
                Assert.True(parsed.Data.Span.SequenceEqual(validPayload));
            }
        }

        [Fact]
        public void ServerEndpoint_FormatsTransportNameAndBracketsIpv6()
        {
            var quicServer = new ServerEndpoint { Address = "www.norgerman.com", Port = 8654 };
            Assert.Equal("www.norgerman.com:8654/quic", quicServer.ToString("quic"));
            Assert.Equal("www.norgerman.com:8654", quicServer.ToString());
            Assert.Equal(quicServer, new ServerEndpoint { Address = "WWW.NORGERMAN.COM", Port = 8654 });

            var ipv6Server = new ServerEndpoint { Address = "::1", Port = 12306 };
            Assert.Equal("[::1]:12306/quic", ipv6Server.ToString("quic"));
            Assert.Equal("[::1]:12306/tcp", ipv6Server.ToString("tcp"));
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private static IConfiguration BuildYamlConfig(string yaml)
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
            return new ConfigurationBuilder().AddYamlStream(ms).Build();
        }

        private static async Task VerifySocks5TcpEchoAsync(IPEndPoint proxyEp, IPEndPoint targetEp, string message)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxyEp);
            client.NoDelay = true;
            using var stream = client.GetStream();

            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            byte[] mRep = new byte[2];
            await stream.ReadExactlyAsync(mRep);
            Assert.Equal(new byte[] { 0x05, 0x00 }, mRep);

            await stream.WriteAsync(BuildSocks5Request(0x01, targetEp));
            byte[] cRep = new byte[10];
            await stream.ReadExactlyAsync(cRep);
            Assert.Equal(0x00, cRep[1]);

            byte[] data = Encoding.UTF8.GetBytes(message);
            await stream.WriteAsync(data);
            await stream.FlushAsync();
            client.Client.Shutdown(SocketShutdown.Send);

            byte[] echoed = await ReadAllBytesAsync(stream);
            Assert.Equal(data, echoed);
        }

        private static async Task VerifyHttpConnectEchoAsync(IPEndPoint proxyEp, IPEndPoint targetEp, string message)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxyEp);
            client.NoDelay = true;
            using var stream = client.GetStream();

            string req = $"CONNECT 127.0.0.1:{targetEp.Port} HTTP/1.1\r\nHost: 127.0.0.1:{targetEp.Port}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
            string reply = await ReadHttpHeadersAsync(stream);
            Assert.StartsWith("HTTP/1.1 200", reply, StringComparison.Ordinal);

            byte[] data = Encoding.UTF8.GetBytes(message);
            await stream.WriteAsync(data);
            await stream.FlushAsync();
            client.Client.Shutdown(SocketShutdown.Send);

            byte[] echoed = await ReadAllBytesAsync(stream);
            Assert.Equal(data, echoed);
        }

        private static async Task VerifyPlainHttpGetAsync(IPEndPoint proxyEp, IPEndPoint originEp, string path)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxyEp);
            client.NoDelay = true;
            using var stream = client.GetStream();

            string req = $"GET http://127.0.0.1:{originEp.Port}{path} HTTP/1.1\r\nHost: 127.0.0.1:{originEp.Port}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
            await stream.FlushAsync();

            string resp = Encoding.UTF8.GetString(await ReadAllBytesAsync(stream));
            Assert.StartsWith("HTTP/1.1 200 OK", resp, StringComparison.Ordinal);
            Assert.Contains($"GET {path} HTTP/1.1", resp, StringComparison.Ordinal);
        }

        private static async Task VerifySocks5UdpEchoAsync(IPEndPoint proxyEndPoint, IPEndPoint udpEchoEndPoint, int payloadSize)
        {
            using var tcpControl = new TcpClient();
            await tcpControl.ConnectAsync(proxyEndPoint);
            using var controlStream = tcpControl.GetStream();
            await controlStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            byte[] mRep = new byte[2];
            await controlStream.ReadExactlyAsync(mRep);

            await controlStream.WriteAsync(BuildSocks5Request(0x03, new IPEndPoint(IPAddress.Any, 0)));
            byte[] rep = new byte[10];
            await controlStream.ReadExactlyAsync(rep);
            Assert.Equal(0x00, rep[1]);
            var relayIp = new IPAddress(rep.AsSpan(4, 4));
            if (relayIp.Equals(IPAddress.Any)) relayIp = IPAddress.Loopback;
            ushort relayPort = BinaryPrimitives.ReadUInt16BigEndian(rep.AsSpan(8, 2));
            var relayEp = new IPEndPoint(relayIp, relayPort);

            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            byte[] payload = RandomNumberGenerator.GetBytes(payloadSize);
            byte[] packBytes = new UdpPackData
            {
                Remote = new SocksRemote { AddressType = SocksRemoteType.IPV4, Address = "127.0.0.1", Port = (ushort)udpEchoEndPoint.Port },
                Data = payload
            }.ToBytes();
            byte[] dgram = new byte[3 + packBytes.Length];
            packBytes.CopyTo(dgram, 3);

            await udp.SendToAsync(dgram, SocketFlags.None, relayEp);
            byte[] recv = new byte[65_535];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var res = await udp.ReceiveFromAsync(recv, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            var parsed = UdpPackData.Parse(recv.AsMemory(3, res.ReceivedBytes - 3));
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
