using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using static Shark.Client.Proxy.PipeConstants;

namespace Shark.Client.Proxy
{
    /// <summary>
    /// Owns the accepted local proxy <see cref="TcpClient"/>, its <see cref="NetworkStream"/>,
    /// its single <see cref="Pipe"/>, and the idempotent single background <c>ReadFromStreamAsync</c> loop.
    /// Shared seamlessly from <see cref="MixedProxyClient"/> to <see cref="Socks5.Socks5Client"/> or
    /// <see cref="Http.HttpProxyClient"/> with zero lost bytes and zero duplicate stream readers.
    /// </summary>
    internal sealed class ProxySocketSession : IDisposable
    {
        private int _readerStarted;
        private int _disposeState;
        private Task? _readFromStreamTask;

        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public Pipe Pipe { get; }
        public CancellationTokenSource LifetimeCancellation { get; }
        public CancellationToken LifetimeToken => LifetimeCancellation.Token;
        public bool SuppressReadErrorLogging { get; set; }

        public ProxySocketSession(TcpClient tcp)
        {
            ArgumentNullException.ThrowIfNull(tcp);
            Client = tcp;
            Client.NoDelay = true;
            Stream = tcp.GetStream();
            Pipe = new Pipe(DefaultPipeOptions);
            LifetimeCancellation = new CancellationTokenSource();
        }

        public void EnsureReaderStarted(ILogger logger, int clientId)
        {
            if (Interlocked.CompareExchange(ref _readerStarted, 1, 0) == 0)
            {
                _readFromStreamTask = ReadFromStreamAsync(logger, clientId);
            }
        }

        public void ShutdownSendQuietly()
        {
            try
            {
                Client.Client.Shutdown(SocketShutdown.Send);
            }
            catch
            {
            }
        }

        private async Task ReadFromStreamAsync(ILogger logger, int clientId)
        {
            var writer = Pipe.Writer;
            var ct = LifetimeToken;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    Memory<byte> memory = writer.GetMemory(4096);
                    int read = await Stream.ReadAsync(memory, ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    writer.Advance(read);
                    FlushResult flushResult = await writer.FlushAsync(ct).ConfigureAwait(false);
                    if (flushResult.IsCompleted || flushResult.IsCanceled)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Local proxy socket read ended for {Id}", clientId);
                }
            }
            catch (Exception ex)
            {
                if (!SuppressReadErrorLogging)
                {
                    logger.LogWarning(ex, "Local proxy socket read failed for {Id}", clientId);
                }
            }
            finally
            {
                try
                {
                    writer.Complete();
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            try
            {
                LifetimeCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try { Pipe.Reader.Complete(); } catch { }
            try { Pipe.Writer.Complete(); } catch { }

            // Use graceful Shutdown(Send) rather than Shutdown(Both) so already-flushed error responses
            // are not wiped by an immediate TCP RST on sockets with unread trailing bytes.
            ShutdownSendQuietly();

            Stream.Dispose();
            Client.Dispose();
            LifetimeCancellation.Dispose();
        }
    }
}
