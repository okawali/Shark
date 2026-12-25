using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shark.Client.Proxy;
using Shark.Net.Client;
using Shark.Net.Server;
using Shark.Server.Net.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Tests
{
    internal static class TestPaths
    {
        public static string PluginsDirectory => Path.Combine(AppContext.BaseDirectory, "plugins");

        public static string RepoRoot
        {
            get
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir is not null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "Shark.slnx")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }

                throw new DirectoryNotFoundException("Could not locate Shark repository root.");
            }
        }
    }

    internal sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset initialUtcNow)
        {
            _utcNow = initialUtcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    internal sealed class DuplexStream : Stream
    {
        private readonly PipeReader _reader;
        private readonly PipeWriter _writer;
        private readonly Stream _readStream;
        private readonly Stream _writeStream;

        private DuplexStream(PipeReader reader, PipeWriter writer)
        {
            _reader = reader;
            _writer = writer;
            _readStream = reader.AsStream();
            _writeStream = writer.AsStream();
        }

        public static (DuplexStream Client, DuplexStream Server) CreatePair()
        {
            var opts = new PipeOptions(pauseWriterThreshold: 0);
            var c2s = new Pipe(opts);
            var s2c = new Pipe(opts);
            return (new DuplexStream(s2c.Reader, c2s.Writer), new DuplexStream(c2s.Reader, s2c.Writer));
        }

        public void CompleteWrite() => _writer.Complete();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _writeStream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _writeStream.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _readStream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _readStream.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _writeStream.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _writeStream.WriteAsync(buffer, cancellationToken);
    }

    /// <summary>
    /// Loopback TCP echo server supporting clean TCP half-close: echoes all bytes until peer FIN,
    /// then sends trailing marker (if configured) and shuts down send cleanly.
    /// </summary>
    internal sealed class TcpEchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private readonly byte[] _eofTrailer;

        public IPEndPoint EndPoint { get; }

        public TcpEchoServer(byte[]? eofTrailer = null)
        {
            _eofTrailer = eofTrailer ?? [];
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            EndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _acceptTask = AcceptLoopAsync(_cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    client.NoDelay = true;
                    _ = HandleClientAsync(client, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var buf = new byte[32 * 1024];
                    while (true)
                    {
                        int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        await stream.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    }

                    if (_eofTrailer.Length > 0)
                    {
                        await stream.WriteAsync(_eofTrailer, ct).ConfigureAwait(false);
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    client.Client.Shutdown(SocketShutdown.Send);
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Loopback HTTP/1.1 origin server that captures raw request headers and echoes them back in the response body.
    /// </summary>
    internal sealed class HttpOriginTestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;

        public IPEndPoint EndPoint { get; }

        public HttpOriginTestServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            EndPoint = (IPEndPoint)_listener.LocalEndpoint;
            _acceptTask = AcceptLoopAsync(_cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    client.NoDelay = true;
                    _ = HandleClientAsync(client, ct);
                }
            }
            catch
            {
            }
        }

        private static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var ms = new MemoryStream();
                    var buf = new byte[4096];
                    int headerEnd = -1;
                    byte[] rawBytes = [];
                    while (ms.Length < 32768)
                    {
                        int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                        if (n == 0) break;
                        ms.Write(buf, 0, n);
                        rawBytes = ms.ToArray();
                        headerEnd = FindHeaderTerminator(rawBytes);
                        if (headerEnd >= 0)
                        {
                            break;
                        }
                    }

                    if (headerEnd < 0)
                    {
                        return;
                    }

                    string rawHeaders = Encoding.ASCII.GetString(rawBytes, 0, headerEnd);
                    var bodyMs = new MemoryStream();
                    int bodyStart = headerEnd + 4;
                    if (rawBytes.Length > bodyStart)
                    {
                        bodyMs.Write(rawBytes, bodyStart, rawBytes.Length - bodyStart);
                    }

                    if (TryParseContentLength(rawHeaders, out int contentLength) && contentLength > 0)
                    {
                        while (bodyMs.Length < contentLength)
                        {
                            int toRead = (int)Math.Min(buf.Length, contentLength - bodyMs.Length);
                            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (n == 0) break;
                            bodyMs.Write(buf, 0, n);
                        }
                    }
                    else if (IsChunked(rawHeaders))
                    {
                        while (!EndsWithChunkTerminator(bodyMs.ToArray()))
                        {
                            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                            if (n == 0) break;
                            bodyMs.Write(buf, 0, n);
                        }
                    }

                    // Drain briefly to verify no unexpected pipelined bytes leaked behind the request body
                    await Task.Delay(25, ct).ConfigureAwait(false);
                    if (client.Available > 0)
                    {
                        int extra = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                        if (extra > 0)
                        {
                            bodyMs.Write(buf, 0, extra);
                        }
                    }

                    string captured = rawHeaders + "\r\n\r\n" + Encoding.UTF8.GetString(bodyMs.ToArray());
                    byte[] body = Encoding.UTF8.GetBytes(captured);
                    string responseHeader = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(responseHeader);
                    await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                    await stream.WriteAsync(body, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private static int FindHeaderTerminator(byte[] data)
        {
            for (int i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static bool TryParseContentLength(string headers, out int length)
        {
            length = 0;
            foreach (string line in headers.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    return int.TryParse(line["Content-Length:".Length..].Trim(), out length);
                }
            }
            return false;
        }

        private static bool IsChunked(string headers)
            => headers.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
               && headers.Contains("chunked", StringComparison.OrdinalIgnoreCase);

        private static bool EndsWithChunkTerminator(byte[] raw)
        {
            string text = Encoding.ASCII.GetString(raw);
            return text.EndsWith("0\r\n\r\n", StringComparison.Ordinal)
                || (text.Contains("\r\n0\r\n", StringComparison.Ordinal) && text.EndsWith("\r\n\r\n", StringComparison.Ordinal));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Loopback UDP echo server supporting datagrams up to 64 KB (including >1472B payloads).
    /// </summary>
    internal sealed class UdpEchoServer : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public IPEndPoint EndPoint { get; }

        public UdpEchoServer()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            _loopTask = LoopAsync(_cts.Token);
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            byte[] buf = new byte[65_535];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var res = await _socket.ReceiveFromAsync(buf, SocketFlags.None, remote, ct).ConfigureAwait(false);
                    if (res.ReceivedBytes > 0)
                    {
                        await _socket.SendToAsync(buf.AsMemory(0, res.ReceivedBytes), SocketFlags.None, res.RemoteEndPoint, ct)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Spins up a real in-process Shark.Server + Shark.Client pair on ephemeral loopback ports (port 0)
    /// using Program.ConfigureServices on both sides, waiting deterministically on ReadyTask & ListeningTask.
    /// </summary>
    internal sealed class EndToEndTunnelHarness : IAsyncDisposable
    {
        private readonly IHost _serverHost;
        private readonly IHost _clientHost;

        public IPEndPoint ServerEndPoint { get; }
        public IPEndPoint ProxyEndPoint { get; }
        public IReadOnlyList<BoundProxyEndpoint> BoundProxyEndpoints { get; }
        public DefaultSharkServer SharkServer { get; }
        public IProxyServer ProxyServer { get; }

        private EndToEndTunnelHarness(
            IHost serverHost,
            IHost clientHost,
            DefaultSharkServer sharkServer,
            IProxyServer proxyServer,
            IPEndPoint serverEndPoint,
            IPEndPoint proxyEndPoint,
            IReadOnlyList<BoundProxyEndpoint> boundProxyEndpoints)
        {
            _serverHost = serverHost;
            _clientHost = clientHost;
            SharkServer = sharkServer;
            ProxyServer = proxyServer;
            ServerEndPoint = serverEndPoint;
            ProxyEndPoint = proxyEndPoint;
            BoundProxyEndpoints = boundProxyEndpoints;
        }

        public static async Task<EndToEndTunnelHarness> StartAsync(
            string transport = "tcp",
            string proxyProtocol = "Socks5",
            string auth = "none",
            string crypto = "aes-256-gcm",
            string keygen = "hkdf",
            string? simpleUser = "alice",
            string? simplePassword = "test-v9-password",
            bool loadPlugins = true,
            int maxPool = 2,
            IDictionary<string, string?>? clientConfigOverrides = null,
            CancellationToken ct = default)
        {
            string? pluginRoot = loadPlugins ? TestPaths.PluginsDirectory : Path.Combine(AppContext.BaseDirectory, "nonexistent-plugins");

            var serverConfigDict = new Dictionary<string, string?>
            {
                ["pluginRoot"] = pluginRoot,
                ["logLevel"] = "Warning",
                ["shark:host"] = "127.0.0.1",
                ["shark:port"] = "0",
                ["shark:transport"] = transport,
                ["shark:auth"] = auth,
                ["shark:crypto"] = crypto,
                ["shark:keygen"] = keygen,
                ["shark:connectTimeoutSeconds"] = "5",
                ["shark:handshakeTimeoutSeconds"] = "5",
                ["shark:maxWaitTimeSeconds"] = "30"
            };
            if (auth == "simple")
            {
                serverConfigDict["simpleAuth:user"] = simpleUser;
                serverConfigDict["simpleAuth:password"] = simplePassword;
            }

            var serverHost = Host.CreateDefaultBuilder()
                .ConfigureAppConfiguration(b => b.Sources.Clear())
                .ConfigureAppConfiguration(b => b.AddInMemoryCollection(serverConfigDict))
                .ConfigureServices((ctx, services) =>
                {
                    Shark.Server.Program.ConfigureServices(services, ctx.Configuration);
                    // Override ISharkServer as singleton so test harness can await ReadyTask deterministically
                    services.AddSingleton<DefaultSharkServer>();
                    services.AddSingleton<ISharkServer>(sp => sp.GetRequiredService<DefaultSharkServer>());
                })
                .Build();

            await serverHost.StartAsync(ct).ConfigureAwait(false);
            var server = serverHost.Services.GetRequiredService<DefaultSharkServer>();
            await server.ReadyTask.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var serverEp = (IPEndPoint)server.LocalEndPoint!;

            var clientConfigDict = new Dictionary<string, string?>
            {
                ["pluginRoot"] = pluginRoot,
                ["logLevel"] = "Warning",
                ["client:host"] = "127.0.0.1",
                ["client:port"] = "0",
                ["client:protocol"] = proxyProtocol,
                ["shark:host"] = "127.0.0.1",
                ["shark:port"] = serverEp.Port.ToString(),
                ["shark:max"] = maxPool.ToString(),
                ["shark:transport"] = transport,
                ["shark:auth"] = auth,
                ["shark:crypto"] = crypto,
                ["shark:keygen"] = keygen,
                ["shark:handshakeTimeout"] = "5",
                ["shark:maxWaitTime"] = "30"
            };
            if (auth == "simple")
            {
                clientConfigDict["simpleAuth:user"] = simpleUser;
                clientConfigDict["simpleAuth:password"] = simplePassword;
            }

            if (clientConfigOverrides is not null)
            {
                foreach (var kv in clientConfigOverrides)
                {
                    if (kv.Value is null)
                    {
                        clientConfigDict.Remove(kv.Key);
                    }
                    else
                    {
                        clientConfigDict[kv.Key] = kv.Value;
                    }
                }
            }

            var clientHost = Host.CreateDefaultBuilder()
                .ConfigureAppConfiguration(b => b.Sources.Clear())
                .ConfigureAppConfiguration(b => b.AddInMemoryCollection(clientConfigDict))
                .ConfigureServices((ctx, services) =>
                {
                    Shark.Client.Program.ConfigureServices(services, ctx.Configuration);
                })
                .Build();

            await clientHost.StartAsync(ct).ConfigureAwait(false);
            var proxyServer = clientHost.Services.GetRequiredService<IProxyServer>();
            var baseProxy = (BaseSocketProxyServer)proxyServer;
            var boundEndpoints = await baseProxy.ListeningEndpointsTask.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var proxyEp = boundEndpoints[0].EndPoint;

            return new EndToEndTunnelHarness(serverHost, clientHost, server, proxyServer, serverEp, proxyEp, boundEndpoints);
        }

        public async ValueTask DisposeAsync()
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _clientHost.StopAsync(stopCts.Token).ConfigureAwait(false); } catch { }
            try { await _serverHost.StopAsync(stopCts.Token).ConfigureAwait(false); } catch { }
            _clientHost.Dispose();
            _serverHost.Dispose();
        }
    }
}
