using Shark.Constants;
using Shark.Net.Transport;
using Shark.Options;
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Plugins.Internal
{
    public sealed class TcpTransport : ITransport
    {
        public string Name => SharkDefaults.DefaultTransportName;
        public bool SupportsNativeStreamMultiplexing => false;

        public async ValueTask<ITransportConnection> ConnectAsync(
            ProxyRemoteOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            Socket? socket = null;
            try
            {
                if (IPAddress.TryParse(options.Remote.Address, out var ip))
                {
                    socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    ConfigureSocket(socket, options.MaxWaitTimeSeconds);
                    await socket.ConnectAsync(new IPEndPoint(ip, options.Remote.Port), cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    // Dual-mode Socket.ConnectAsync(host, port, ct) leverages .NET 10 Happy Eyeballs.
                    socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    ConfigureSocket(socket, options.MaxWaitTimeSeconds);
                    await socket.ConnectAsync(options.Remote.Address, options.Remote.Port, cancellationToken)
                        .ConfigureAwait(false);
                }

                var connection = new TcpTransportConnection(socket);
                socket = null;
                return connection;
            }
            finally
            {
                socket?.Dispose();
            }
        }

        public ValueTask<ITransportListener> ListenAsync(
            BindingOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            var listener = new TcpListener(options.EndPoint);
            try
            {
                if (options.EndPoint.Address.Equals(IPAddress.IPv6Any))
                {
                    listener.Server.DualMode = true;
                }

                listener.Start(options.Backlog);
                return ValueTask.FromResult<ITransportListener>(
                    new TcpTransportListener(listener, options.MaxWaitTimeSeconds));
            }
            catch
            {
                listener.Dispose();
                throw;
            }
        }

        internal static void ConfigureSocket(Socket socket, int maxWaitSeconds)
        {
            socket.NoDelay = true;

            int keepAliveTime = Math.Max(1, maxWaitSeconds);
            int keepAliveInterval = Math.Max(1, keepAliveTime / 3);
            const int keepAliveRetryCount = 3;

            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, keepAliveTime);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, keepAliveInterval);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, keepAliveRetryCount);
            }
            catch
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                }
                catch
                {
                }
            }
        }
    }

    internal sealed class TcpTransportListener : ITransportListener
    {
        private readonly TcpListener _listener;
        private readonly int _maxWaitSeconds;
        private int _disposed;

        public EndPoint LocalEndPoint { get; }

        public TcpTransportListener(TcpListener listener, int maxWaitSeconds)
        {
            _listener = listener;
            _maxWaitSeconds = maxWaitSeconds;
            LocalEndPoint = listener.LocalEndpoint;
        }

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var socket = await _listener.AcceptSocketAsync(cancellationToken).ConfigureAwait(false);
            TcpTransport.ConfigureSocket(socket, _maxWaitSeconds);
            return new TcpTransportConnection(socket);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _listener.Stop();
                }
                catch
                {
                }

                _listener.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }

    internal sealed class TcpTransportConnection : ITransportConnection
    {
        private readonly Socket _socket;
        private readonly NetworkStream _networkStream;
        private int _primaryStreamClaimed;
        private int _closed;

        public EndPoint? RemoteEndPoint { get; }
        public EndPoint? LocalEndPoint { get; }
        public bool SupportsNativeStreamMultiplexing => false;
        public ReadOnlyMemory<byte> ChannelBinding => ReadOnlyMemory<byte>.Empty;

        public TcpTransportConnection(Socket socket)
        {
            _socket = socket;
            RemoteEndPoint = SafeGetEndPoint(() => socket.RemoteEndPoint);
            LocalEndPoint = SafeGetEndPoint(() => socket.LocalEndPoint);
            _networkStream = new NetworkStream(socket, ownsSocket: false);
        }

        public ValueTask<ITransportStream> OpenStreamAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ClaimPrimaryStream();
        }

        public ValueTask<ITransportStream> AcceptStreamAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ClaimPrimaryStream();
        }

        private ValueTask<ITransportStream> ClaimPrimaryStream()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);

            if (Interlocked.Exchange(ref _primaryStreamClaimed, 1) != 0)
            {
                throw new NotSupportedException(
                    "TCP transport does not support native stream multiplexing; only one primary stream is available per connection.");
            }

            return ValueTask.FromResult<ITransportStream>(new TcpTransportStream(_socket, _networkStream));
        }

        public ValueTask CloseAsync(long errorCode = 0, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    _socket.Shutdown(SocketShutdown.Both);
                }
                catch
                {
                }

                try
                {
                    _networkStream.Dispose();
                }
                catch
                {
                }

                try
                {
                    _socket.Dispose();
                }
                catch
                {
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => CloseAsync();

        private static EndPoint? SafeGetEndPoint(Func<EndPoint?> getter)
        {
            try
            {
                return getter();
            }
            catch
            {
                return null;
            }
        }
    }

    internal sealed class TcpTransportStream : ITransportStream
    {
        private readonly Socket _socket;
        private readonly NetworkStream _stream;
        private int _disposed;

        public TcpTransportStream(Socket socket, NetworkStream stream)
        {
            _socket = socket;
            _stream = stream;
        }

        public Stream AsStream() => _stream;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.ReadAsync(buffer, cancellationToken);

        public ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.ReadExactlyAsync(buffer, cancellationToken);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.WriteAsync(buffer, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
            => new(_stream.FlushAsync(cancellationToken));

        public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                _socket.Shutdown(SocketShutdown.Send);
            }
            catch
            {
            }

            return ValueTask.CompletedTask;
        }

        public void Abort()
        {
            try
            {
                _socket.Shutdown(SocketShutdown.Both);
            }
            catch
            {
            }

            try
            {
                _socket.Dispose();
            }
            catch
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _stream.Dispose();
                }
                catch
                {
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
