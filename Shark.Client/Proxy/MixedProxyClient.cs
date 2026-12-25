using Microsoft.Extensions.Logging;
using Shark.Client.Net;
using Shark.Client.Proxy.Http;
using Shark.Client.Proxy.Socks5;
using Shark.Client.Proxy.Socks5.Constants;
using Shark.Constants;
using Shark.Data;
using Shark.Net.Client;
using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Proxy
{
    /// <summary>
    /// Auto-detecting <see cref="ProxyProtocol.Mixed"/> local proxy client that peeks the first byte from
    /// a single shared <see cref="ProxySocketSession"/> (<c>PipeReader</c>) with zero lost bytes and zero
    /// duplicate stream readers, dispatching <c>0x05</c> to <see cref="Socks5Client"/> and ASCII uppercase
    /// HTTP methods (<c>'A'..'Z'</c>) to <see cref="HttpProxyClient"/>.
    /// </summary>
    [SkipLocalsInit]
    internal sealed class MixedProxyClient : ProxyClient
    {
        private readonly ProxySocketSession _session;
        private readonly ILogger<Socks5Client> _socksLogger;
        private readonly ILogger<HttpProxyClient> _httpLogger;
        private ProxyClient? _inner;

        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }

        public MixedProxyClient(
            int id,
            TcpClient tcp,
            IProxyServer server,
            ILogger<MixedProxyClient> logger,
            ILogger<Socks5Client> socksLogger,
            ILogger<HttpProxyClient> httpLogger,
            IServiceProvider serviceProvider) : base(id, server)
        {
            _session = new ProxySocketSession(tcp);
            Logger = logger;
            _socksLogger = socksLogger;
            _httpLogger = httpLogger;
            ServiceProvider = serviceProvider;
        }

        internal override void AttachTunnel(ITunnelClient tunnel)
        {
            base.AttachTunnel(tunnel);
            _inner?.AttachTunnel(tunnel);
        }

        public override async Task<HostData> StartAndProcessRequest(CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
            var ct = linkedCts.Token;

            _session.EnsureReaderStarted(Logger, Id);

            var reader = _session.Pipe.Reader;
            byte firstByte;
            while (true)
            {
                ReadResult read = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;

                if (!buffer.IsEmpty)
                {
                    firstByte = buffer.FirstSpan[0];
                    // 1-arg AdvanceTo(buffer.Start) leaves byte[0] and all trailing bytes unconsumed AND unexamined!
                    reader.AdvanceTo(buffer.Start);
                    break;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (read.IsCompleted || read.IsCanceled)
                {
                    reader.Complete();
                    throw new InvalidOperationException("Client closed connection before sending protocol bytes.");
                }
            }

            if (firstByte == Socks.VERSION)
            {
                _inner = new Socks5Client(Id, _session, Server, _socksLogger, ServiceProvider);
            }
            else if (firstByte is >= (byte)'A' and <= (byte)'Z')
            {
                _inner = new HttpProxyClient(Id, _session, Server, _httpLogger, ServiceProvider);
            }
            else
            {
                reader.Complete();
                throw new InvalidOperationException($"Unsupported protocol byte 0x{firstByte:X2} on Mixed proxy endpoint.");
            }

            return await _inner.StartAndProcessRequest(cancellationToken).ConfigureAwait(false);
        }

        internal override Task RunTunnelSessionAsync(ITunnelStream tunnelStream, CancellationToken cancellationToken = default)
        {
            if (_inner is null)
            {
                throw new InvalidOperationException("Mixed proxy protocol has not been detected.");
            }

            return _inner.RunTunnelSessionAsync(tunnelStream, cancellationToken);
        }

        internal override Task SendConnectFailedAsync(MuxConnectStatus status, CancellationToken cancellationToken = default)
        {
            return _inner is null
                ? Task.CompletedTask
                : _inner.SendConnectFailedAsync(status, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_inner is not null)
            {
                return _inner.ReadAsync(buffer, cancellationToken);
            }

            throw new InvalidOperationException("Mixed proxy protocol has not been detected.");
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return _inner is not null
                ? _inner.WriteAsync(buffer, cancellationToken)
                : _session.Stream.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken = default)
        {
            return _inner is not null
                ? _inner.FlushAsync(cancellationToken)
                : _session.Stream.FlushAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_inner is not null)
                {
                    _inner.Dispose();
                }
                else
                {
                    _session.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
