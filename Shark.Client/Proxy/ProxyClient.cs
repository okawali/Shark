using Microsoft.Extensions.Logging;
using Shark.Client.Net;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Net.Client;
using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Client.Proxy
{
    [SkipLocalsInit]
    public abstract class ProxyClient(int id, IProxyServer server) : IProxyClient
    {
        private int _disposeState;

        public int Id { get; } = id;
        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public IProxyServer Server { get; } = server;
        public ISharkClient Shark { get; private set; } = null!;
        public abstract ILogger Logger { get; }
        public abstract IServiceProvider ServiceProvider { get; }

#pragma warning disable CS0067
        public virtual event Action<ISocketClient>? RemoteDisconnected;
#pragma warning restore CS0067

        internal virtual void AttachTunnel(ITunnelClient tunnel)
        {
            Shark = tunnel;
        }

        public abstract Task<HostData> StartAndProcessRequest(CancellationToken cancellationToken = default);

        public virtual Task<bool> ProcessSharkData(BlockData block, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(false);
        }

        internal abstract Task RunTunnelSessionAsync(ITunnelStream tunnelStream, CancellationToken cancellationToken = default);

        internal abstract Task SendConnectFailedAsync(MuxConnectStatus status, CancellationToken cancellationToken = default);

        public abstract ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        public abstract ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
        public abstract Task FlushAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// High-throughput full-duplex TCP pump bridging the local client (<paramref name="reader"/> / <paramref name="localStream"/>)
        /// and the remote <see cref="ITunnelStream"/> with pooled 64 KB buffers and lossless RFC 793 half-close propagation.
        /// </summary>
        private protected async Task RunTcpBridgeAsync(
            PipeReader reader,
            NetworkStream localStream,
            Socket localSocket,
            ITunnelStream tunnelStream,
            CancellationToken cancellationToken)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sessionToken = sessionCts.Token;

            var uplinkTask = PumpTcpUplinkAsync(reader, tunnelStream, sessionCts, sessionToken);
            var downlinkTask = PumpTcpDownlinkAsync(localStream, localSocket, tunnelStream, sessionCts, sessionToken);

            await Task.WhenAll(uplinkTask, downlinkTask).ConfigureAwait(false);
        }

        private async Task PumpTcpUplinkAsync(
            PipeReader reader,
            ITunnelStream tunnelStream,
            CancellationTokenSource sessionCts,
            CancellationToken sessionToken)
        {
            try
            {
                while (true)
                {
                    ReadResult read = await reader.ReadAsync(sessionToken).ConfigureAwait(false);
                    ReadOnlySequence<byte> buffer = read.Buffer;

                    if (read.IsCanceled)
                    {
                        break;
                    }

                    if (!buffer.IsEmpty)
                    {
                        await WriteSequenceChunkedAsync(tunnelStream, buffer, sessionToken).ConfigureAwait(false);
                    }

                    reader.AdvanceTo(buffer.End);

                    if (read.IsCompleted)
                    {
                        // Propagate TCP FIN half-close without cancelling the downlink response stream.
                        await tunnelStream.CompleteWritesAsync(sessionToken).ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or SocketException or TunnelTransportException)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "TCP uplink closed for proxy client {Id}", Id);
                }

                tunnelStream.Abort();
                CancelSessionQuietly(sessionCts);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Unexpected TCP uplink error for proxy client {Id}", Id);
                tunnelStream.Abort();
                CancelSessionQuietly(sessionCts);
            }
        }

        private protected async Task PumpTcpDownlinkAsync(
            NetworkStream localStream,
            Socket localSocket,
            ITunnelStream tunnelStream,
            CancellationTokenSource sessionCts,
            CancellationToken sessionToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(PipeConstants.CopyBufferSize);
            try
            {
                while (true)
                {
                    int read = await tunnelStream.ReadAsync(
                        buffer.AsMemory(0, PipeConstants.CopyBufferSize),
                        sessionToken).ConfigureAwait(false);

                    if (read == 0)
                    {
                        // Propagate clean remote EOF (HALF_CLOSE / FIN) to local proxy client without cancelling uplink.
                        try
                        {
                            localSocket.Shutdown(SocketShutdown.Send);
                        }
                        catch
                        {
                        }
                        break;
                    }

                    await localStream.WriteAsync(buffer.AsMemory(0, read), sessionToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or SocketException or TunnelTransportException)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(ex, "TCP downlink closed for proxy client {Id}", Id);
                }

                tunnelStream.Abort();
                CancelSessionQuietly(sessionCts);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Unexpected TCP downlink error for proxy client {Id}", Id);
                tunnelStream.Abort();
                CancelSessionQuietly(sessionCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private protected static async ValueTask WriteSequenceChunkedAsync(
            ITunnelStream tunnelStream,
            ReadOnlySequence<byte> sequence,
            CancellationToken cancellationToken)
        {
            if (sequence.IsEmpty)
            {
                return;
            }

            if (sequence.IsSingleSegment)
            {
                await WriteChunkedAsync(tunnelStream, sequence.First, cancellationToken).ConfigureAwait(false);
                return;
            }

            foreach (ReadOnlyMemory<byte> segment in sequence)
            {
                if (!segment.IsEmpty)
                {
                    await WriteChunkedAsync(tunnelStream, segment, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private protected static async ValueTask WriteChunkedAsync(
            ITunnelStream tunnelStream,
            ReadOnlyMemory<byte> segment,
            CancellationToken cancellationToken)
        {
            if (segment.Length <= SharkDefaults.MaxDataFramePayloadLength)
            {
                await tunnelStream.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
                return;
            }

            int offset = 0;
            while (offset < segment.Length)
            {
                int chunkLen = Math.Min(segment.Length - offset, SharkDefaults.MaxDataFramePayloadLength);
                await tunnelStream.WriteAsync(segment.Slice(offset, chunkLen), cancellationToken).ConfigureAwait(false);
                offset += chunkLen;
            }
        }

        private protected static void CancelSessionQuietly(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            Volatile.Write(ref _disposeState, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) == 0)
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }
        }
    }
}
