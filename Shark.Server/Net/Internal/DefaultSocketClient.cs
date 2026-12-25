using Microsoft.Extensions.Logging;
using Shark.Net;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    internal sealed class DefaultSocketClient : ISocketClient
    {
        private readonly CancellationTokenSource _lifetimeCancellation;
        private readonly Socket _socket;
        private int _disposeState;
        private int _sendShutdown;

        public event Action<ISocketClient>? RemoteDisconnected;
        public int Id { get; }
        public bool Disposed => Volatile.Read(ref _disposeState) != 0;
        public ILogger Logger { get; }
        public IServiceProvider ServiceProvider { get; }

        public DefaultSocketClient(
            int id,
            Socket socket,
            IServiceProvider serviceProvider,
            ILogger<DefaultSocketClient> logger,
            CancellationToken lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(socket);
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);

            _socket = socket;
            Id = id;
            Logger = logger;
            ServiceProvider = serviceProvider;
            _lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        }

        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);

            if (!cancellationToken.CanBeCanceled)
            {
                int read = await _socket.ReceiveAsync(buffer, SocketFlags.None, _lifetimeCancellation.Token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    OnRemoteReadEof();
                }
                return read;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeCancellation.Token,
                cancellationToken);
            int bytesRead = await _socket.ReceiveAsync(buffer, SocketFlags.None, linkedCts.Token)
                .ConfigureAwait(false);
            if (bytesRead == 0)
            {
                OnRemoteReadEof();
            }
            return bytesRead;
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (buffer.IsEmpty)
            {
                return;
            }

            if (!cancellationToken.CanBeCanceled)
            {
                await SendAllAsync(buffer, _lifetimeCancellation.Token).ConfigureAwait(false);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeCancellation.Token,
                cancellationToken);
            await SendAllAsync(buffer, linkedCts.Token).ConfigureAwait(false);
        }

        public void ShutdownSend()
        {
            if (Disposed || Interlocked.Exchange(ref _sendShutdown, 1) != 0)
            {
                return;
            }

            try
            {
                _socket.Shutdown(SocketShutdown.Send);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        }

        private async ValueTask SendAllAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            while (!buffer.IsEmpty)
            {
                int sent = await _socket.SendAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                if (sent == 0)
                {
                    throw new IOException($"Remote TCP socket {Id} closed while writing.");
                }
                buffer = buffer[sent..];
            }
        }

        private void OnRemoteReadEof()
        {
            // Do NOT cancel _lifetimeCancellation here so TCP write-side half-close remains functional.
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Remote TCP socket {Id} signaled read EOF", Id);
            }
            RemoteDisconnected?.Invoke(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            try
            {
                _lifetimeCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
            }

            _socket.Dispose();
            _lifetimeCancellation.Dispose();
            RemoteDisconnected = null;
        }
    }
}
