using Microsoft.Extensions.Logging;
using Shark.Client.Net;
using Shark.Constants;
using Shark.Data;
using Shark.Net.Client;
using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Shark.Client.Proxy.PipeConstants;

namespace Shark.Client.Proxy.Http
{
    [SkipLocalsInit]
    internal sealed class HttpProxyClient : ProxyClient
    {
        private const int MaxChunkLineBytes = 4096;

        private static readonly byte[] CrlfBytes = [(byte)'\r', (byte)'\n'];
        private static readonly byte[] ConnectionEstablishedBytes =
            Encoding.ASCII.GetBytes(new HttpProxyResponse(HttpProxyStatus.CONNECTION_ESTABLISHED).ToString());
        private static readonly byte[] BadRequestBytes =
            Encoding.ASCII.GetBytes(new HttpProxyResponse(HttpProxyStatus.BAD_REQUEST).ToString());
        private static readonly byte[] HeaderTooLargeBytes =
            Encoding.ASCII.GetBytes(new HttpProxyResponse(HttpProxyStatus.REQUEST_HEADER_FIELDS_TOO_LARGE).ToString());
        private static readonly byte[] BadGatewayBytes =
            Encoding.ASCII.GetBytes(new HttpProxyResponse(HttpProxyStatus.BAD_GATEWAY).ToString());
        private static readonly byte[] GatewayTimeoutBytes =
            Encoding.ASCII.GetBytes(new HttpProxyResponse(HttpProxyStatus.GATEWAY_TIMEOUT).ToString());

        private readonly ProxySocketSession _session;
        private readonly HttpProxyRequest _request;

        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }

        public HttpProxyClient(
            int id,
            TcpClient tcp,
            IProxyServer server,
            ILogger<HttpProxyClient> logger,
            IServiceProvider serviceProvider)
            : this(id, new ProxySocketSession(tcp), server, logger, serviceProvider)
        {
        }

        internal HttpProxyClient(
            int id,
            ProxySocketSession session,
            IProxyServer server,
            ILogger<HttpProxyClient> logger,
            IServiceProvider serviceProvider) : base(id, server)
        {
            ServiceProvider = serviceProvider;
            Logger = logger;
            _session = session;
            _request = new HttpProxyRequest();
        }

        public override Task<HostData> StartAndProcessRequest(CancellationToken cancellationToken = default)
        {
            _session.EnsureReaderStarted(Logger, Id);
            return ProcessRequestAsync(cancellationToken);
        }

        private async Task<HostData> ProcessRequestAsync(CancellationToken cancellationToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
            var ct = linkedCts.Token;

            var reader = _session.Pipe.Reader;
            bool valid = false;
            bool firstLineDone = false;
            bool noValidData = false;
            bool headerParsed = false;
            bool headerTooLarge = false;
            long totalHeaderBytes = 0;

            while (true)
            {
                ReadResult result = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                // Quick sanity check on first character of HTTP method token
                if (!firstLineDone && !buffer.IsEmpty)
                {
                    byte first = buffer.FirstSpan[0];
                    if (first < (byte)'A' || first > (byte)'Z')
                    {
                        reader.AdvanceTo(buffer.End);
                        break;
                    }
                }

                SequencePosition? position = buffer.PositionOf((byte)'\n');
                while (position is not null)
                {
                    ReadOnlySequence<byte> lineSlice = buffer.Slice(0, position.Value);
                    totalHeaderBytes += lineSlice.Length + 1;
                    if (totalHeaderBytes > MaxHttpHeaderBytes)
                    {
                        headerTooLarge = true;
                        break;
                    }

                    string line = DecodeHttpLine(lineSlice);
                    buffer = buffer.Slice(buffer.GetPosition(1, position.Value));

                    if (!firstLineDone)
                    {
                        valid = _request.ParseFirstLine(line);
                        firstLineDone = true;
                        if (!valid)
                        {
                            break;
                        }
                    }
                    else
                    {
                        if (line.Length == 0)
                        {
                            valid = _request.FinalizeHeaders();
                            headerParsed = valid;
                            break;
                        }

                        if (!_request.ParseHeader(line))
                        {
                            valid = false;
                            break;
                        }
                    }

                    position = buffer.PositionOf((byte)'\n');
                }

                // When headers are complete, mark any pipelined body / TLS ClientHello bytes remaining in buffer as
                // unexamined (1-arg AdvanceTo) so body/tunnel forwarding flushes them immediately without blocking.
                if (headerParsed)
                {
                    reader.AdvanceTo(buffer.Start);
                    break;
                }

                // Check remaining incomplete header line bytes against the 32 KB total header limit.
                if (!headerTooLarge && totalHeaderBytes + buffer.Length > MaxHttpHeaderBytes)
                {
                    headerTooLarge = true;
                }

                // Pass 2-arg AdvanceTo(consumed, examined) so partial header reads suspend at 0% CPU.
                reader.AdvanceTo(buffer.Start, buffer.End);

                if (headerTooLarge || (firstLineDone && !valid))
                {
                    break;
                }

                if (result.IsCompleted || result.IsCanceled)
                {
                    noValidData = true;
                    break;
                }
            }

            if (headerTooLarge)
            {
                await WriteErrorReplyQuietlyAsync(HeaderTooLargeBytes, ct).ConfigureAwait(false);
                reader.Complete();
                throw new InvalidOperationException($"HTTP proxy request header exceeded {MaxHttpHeaderBytes} bytes.");
            }

            if (valid && headerParsed && !noValidData)
            {
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("Connecting to {Host}, {Id}", _request.HostData, Id);
                }
                return _request.HostData;
            }

            if (noValidData)
            {
                reader.Complete();
                throw new InvalidOperationException("HTTP proxy client closed before completing request headers.");
            }

            await WriteErrorReplyQuietlyAsync(BadRequestBytes, ct).ConfigureAwait(false);
            reader.Complete();
            throw new InvalidOperationException("HTTP proxy request is malformed or unsupported.");
        }

        private static string DecodeHttpLine(ReadOnlySequence<byte> lineSlice)
        {
            if (lineSlice.IsEmpty)
            {
                return string.Empty;
            }

            if (lineSlice.IsSingleSegment)
            {
                ReadOnlySpan<byte> span = lineSlice.FirstSpan;
                if (!span.IsEmpty && span[^1] == (byte)'\r')
                {
                    span = span[..^1];
                }
                return Encoding.Latin1.GetString(span);
            }

            int length = checked((int)lineSlice.Length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                lineSlice.CopyTo(rented);
                int trimmedLength = length > 0 && rented[length - 1] == (byte)'\r' ? length - 1 : length;
                return Encoding.Latin1.GetString(rented.AsSpan(0, trimmedLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        internal override async Task RunTunnelSessionAsync(ITunnelStream tunnelStream, CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
            var ct = linkedCts.Token;

            if (_request.IsConnect)
            {
                // Send 200 Connection Established strictly BEFORE starting downlink reads so immediate origin banners
                // can never race or corrupt the handshake reply.
                await _session.Stream.WriteAsync(ConnectionEstablishedBytes, ct).ConfigureAwait(false);
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("{Host} connected, {Id}", _request.HostData, Id);
                }

                await RunTcpBridgeAsync(_session.Pipe.Reader, _session.Stream, _session.Client.Client, tunnelStream, ct)
                    .ConfigureAwait(false);
                return;
            }

            // Plain HTTP: forward canonicalized header (with Connection: close), then strictly bound body forwarding
            // to Content-Length / chunked framing so pipelined requests cannot smuggle across origins and HTTP/1.1
            // keep-alive clients never deadlock waiting for local FIN.
            byte[] rewrittenHeader = _request.GenerateHttpHeader();
            await tunnelStream.WriteAsync(rewrittenHeader, ct).ConfigureAwait(false);

            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("{Host} connected (plain HTTP, framing={Framing}), {Id}", _request.HostData, _request.BodyFraming, Id);
            }

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);

            var bodyTask = PumpPlainHttpBodyAsync(_session.Pipe.Reader, tunnelStream, _request, sessionCts, bodyCts.Token);
            var downlinkTask = PumpPlainHttpDownlinkAsync(tunnelStream, sessionCts, bodyCts, sessionCts.Token);

            await Task.WhenAll(bodyTask, downlinkTask).ConfigureAwait(false);
            _session.ShutdownSendQuietly();
        }

        private async Task PumpPlainHttpDownlinkAsync(
            ITunnelStream tunnelStream,
            CancellationTokenSource sessionCts,
            CancellationTokenSource bodyCts,
            CancellationToken sessionToken)
        {
            try
            {
                await PumpTcpDownlinkAsync(_session.Stream, _session.Client.Client, tunnelStream, sessionCts, sessionToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                // Once the origin has finished sending its Connection: close response, cancel any stalled
                // request-body reader (for example, an early 413/401 rejection from the origin).
                CancelSessionQuietly(bodyCts);
            }
        }

        private async Task PumpPlainHttpBodyAsync(
            PipeReader reader,
            ITunnelStream tunnelStream,
            HttpProxyRequest request,
            CancellationTokenSource sessionCts,
            CancellationToken ct)
        {
            // Framing == None or Content-Length: 0 -> forward 0 bytes and DO NOT send early FIN
            // (Nginx/Kestrel/Envoy treat early client FIN before response as RequestAborted).
            if (request.BodyFraming == HttpBodyFraming.None
                || (request.BodyFraming == HttpBodyFraming.ContentLength && request.ContentLength == 0))
            {
                return;
            }

            try
            {
                if (request.BodyFraming == HttpBodyFraming.ContentLength)
                {
                    await ForwardExactBytesAsync(reader, tunnelStream, request.ContentLength, ct).ConfigureAwait(false);
                    return;
                }

                await ForwardChunkedBodyAsync(reader, tunnelStream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "Plain HTTP body forwarding failed for {Id}", Id);
                }

                tunnelStream.Abort();
                CancelSessionQuietly(sessionCts);
            }
        }

        private static async Task ForwardExactBytesAsync(
            PipeReader reader,
            ITunnelStream tunnelStream,
            long remaining,
            CancellationToken ct)
        {
            while (remaining > 0)
            {
                ReadResult read = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;

                if (read.IsCanceled)
                {
                    throw new OperationCanceledException(ct);
                }

                if (!buffer.IsEmpty)
                {
                    long toForward = Math.Min(remaining, buffer.Length);
                    ReadOnlySequence<byte> slice = buffer.Slice(0, toForward);
                    await WriteSequenceChunkedAsync(tunnelStream, slice, ct).ConfigureAwait(false);
                    remaining -= toForward;
                    // Leave any bytes past Content-Length unconsumed and unforwarded.
                    reader.AdvanceTo(slice.End);
                    continue;
                }

                reader.AdvanceTo(buffer.End);
                if (read.IsCompleted)
                {
                    throw new IOException($"HTTP client closed before sending all {remaining} remaining body bytes.");
                }
            }
        }

        private static async Task ForwardChunkedBodyAsync(
            PipeReader reader,
            ITunnelStream tunnelStream,
            CancellationToken ct)
        {
            while (true)
            {
                (string sizeLine, byte[] rawLineWithCrlf) = await ReadCrlfLineAsync(reader, MaxChunkLineBytes, ct).ConfigureAwait(false);
                if (!TryParseChunkSize(sizeLine, out long chunkSize))
                {
                    throw new InvalidDataException($"Invalid HTTP chunk-size line '{sizeLine}'.");
                }

                await tunnelStream.WriteAsync(rawLineWithCrlf, ct).ConfigureAwait(false);

                if (chunkSize == 0)
                {
                    // Forward optional trailer headers until the terminating empty CRLF line.
                    long trailerBytes = 0;
                    while (true)
                    {
                        (string trailerLine, byte[] rawTrailer) = await ReadCrlfLineAsync(reader, MaxHttpHeaderBytes, ct)
                            .ConfigureAwait(false);
                        trailerBytes += rawTrailer.Length;
                        if (trailerBytes > MaxHttpHeaderBytes)
                        {
                            throw new InvalidDataException("HTTP chunked trailers exceeded maximum allowed size.");
                        }

                        await tunnelStream.WriteAsync(rawTrailer, ct).ConfigureAwait(false);
                        if (trailerLine.Length == 0)
                        {
                            return;
                        }
                    }
                }

                await ForwardExactBytesAsync(reader, tunnelStream, chunkSize, ct).ConfigureAwait(false);
                await ConsumeAndForwardCrlfAsync(reader, tunnelStream, ct).ConfigureAwait(false);
            }
        }

        private static async Task<(string Line, byte[] RawWithCrlf)> ReadCrlfLineAsync(
            PipeReader reader,
            int maxLineBytes,
            CancellationToken ct)
        {
            while (true)
            {
                ReadResult read = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;

                if (read.IsCanceled)
                {
                    throw new OperationCanceledException(ct);
                }

                SequencePosition? lfPos = buffer.PositionOf((byte)'\n');
                if (lfPos is not null)
                {
                    SequencePosition lineEnd = buffer.GetPosition(1, lfPos.Value);
                    ReadOnlySequence<byte> rawSlice = buffer.Slice(0, lineEnd);
                    if (rawSlice.Length > maxLineBytes || rawSlice.Length < 2)
                    {
                        reader.AdvanceTo(lineEnd);
                        throw new InvalidDataException("HTTP chunked line is missing CRLF or exceeds maximum length.");
                    }

                    byte[] rawBytes = rawSlice.ToArray();
                    reader.AdvanceTo(lineEnd);

                    if (rawBytes[^2] != (byte)'\r' || rawBytes[^1] != (byte)'\n')
                    {
                        throw new InvalidDataException("HTTP chunked line must terminate with CRLF.");
                    }

                    string line = Encoding.Latin1.GetString(rawBytes, 0, rawBytes.Length - 2);
                    return (line, rawBytes);
                }

                if (buffer.Length > maxLineBytes)
                {
                    reader.AdvanceTo(buffer.End);
                    throw new InvalidDataException("HTTP chunked line exceeded maximum length.");
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (read.IsCompleted)
                {
                    throw new IOException("HTTP client closed unexpectedly mid-chunked body.");
                }
            }
        }

        private static async Task ConsumeAndForwardCrlfAsync(
            PipeReader reader,
            ITunnelStream tunnelStream,
            CancellationToken ct)
        {
            while (true)
            {
                ReadResult read = await reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;

                if (read.IsCanceled)
                {
                    throw new OperationCanceledException(ct);
                }

                if (buffer.Length >= 2)
                {
                    ReadOnlySequence<byte> crlfSlice = buffer.Slice(0, 2);
                    Span<byte> twoBytes = stackalloc byte[2];
                    crlfSlice.CopyTo(twoBytes);
                    reader.AdvanceTo(crlfSlice.End);

                    if (twoBytes[0] != (byte)'\r' || twoBytes[1] != (byte)'\n')
                    {
                        throw new InvalidDataException("HTTP chunk data must be followed by CRLF.");
                    }

                    await tunnelStream.WriteAsync(CrlfBytes, ct).ConfigureAwait(false);
                    return;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (read.IsCompleted)
                {
                    throw new IOException("HTTP client closed before terminating chunk CRLF.");
                }
            }
        }

        private static bool TryParseChunkSize(string line, out long chunkSize)
        {
            chunkSize = 0;
            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            int semicolon = line.IndexOf(';');
            ReadOnlySpan<char> sizePart = semicolon >= 0 ? line.AsSpan(0, semicolon) : line.AsSpan();
            sizePart = sizePart.TrimEnd(" \t");
            if (sizePart.IsEmpty || sizePart.Length > 15)
            {
                return false;
            }

            for (int i = 0; i < sizePart.Length; i++)
            {
                if (!Uri.IsHexDigit(sizePart[i]))
                {
                    return false;
                }
            }

            return long.TryParse(sizePart, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out chunkSize)
                && chunkSize >= 0;
        }

        internal override async Task SendConnectFailedAsync(MuxConnectStatus status, CancellationToken cancellationToken = default)
        {
            byte[] reply = status == MuxConnectStatus.TimedOut ? GatewayTimeoutBytes : BadGatewayBytes;
            await WriteErrorReplyQuietlyAsync(reply, cancellationToken).ConfigureAwait(false);

            Logger.LogWarning("Connect to {Host} failed ({Status}), {Id}", _request.HostData, status, Id);
        }

        private async Task WriteErrorReplyQuietlyAsync(ReadOnlyMemory<byte> responseBytes, CancellationToken cancellationToken)
        {
            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _session.LifetimeToken);
                await _session.Stream.WriteAsync(responseBytes, linkedCts.Token).ConfigureAwait(false);
                await _session.Stream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                _session.ShutdownSendQuietly();
            }
            catch
            {
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _session.Dispose();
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
