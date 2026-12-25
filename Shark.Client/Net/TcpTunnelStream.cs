using Shark.Constants;
using Shark.Data;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Shark.Client.Net
{
    /// <summary>
    /// A single proxied TCP or UDP flow multiplexed over a single-stream framed v9 <see cref="SharkClient"/> tunnel.
    /// Uses a bounded inbound <see cref="Channel{T}"/> so backpressure is enforced and queued
    /// <c>DATA</c> frames always drain in exact order before <c>HALF_CLOSE</c> / <c>DISCONNECT</c> EOF.
    /// </summary>
    [SkipLocalsInit]
    internal sealed class TcpTunnelStream : ITunnelStream
    {
        internal const int InboundChannelCapacity = 64;

        private readonly SharkClient _owner;
        private readonly Channel<ReadOnlyMemory<byte>> _inboundChannel;
        private readonly TaskCompletionSource<MuxConnectStatus> _connectTcs;

        private ReadOnlyMemory<byte> _pendingRead;
        private int _sendSequence;
        private int _writesCompleted;
        private int _remoteDisconnected;
        private int _localClosed;

        public int StreamId { get; }
        public RemoteType RemoteType { get; }

        public TcpTunnelStream(SharkClient owner, int streamId, RemoteType remoteType)
        {
            _owner = owner;
            StreamId = streamId;
            RemoteType = remoteType;
            _inboundChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(InboundChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            _connectTcs = new TaskCompletionSource<MuxConnectStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Task<MuxConnectStatus> WaitConnectAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return _connectTcs.Task.WaitAsync(timeout, cancellationToken);
        }

        internal void CompleteConnect(MuxConnectStatus status)
        {
            if (status != MuxConnectStatus.Connected)
            {
                Volatile.Write(ref _remoteDisconnected, 1);
                _inboundChannel.Writer.TryComplete();
            }

            _connectTcs.TrySetResult(status);
        }

        internal async ValueTask EnqueueInboundDataAsync(ReadOnlyMemory<byte> payload, CancellationToken tunnelToken)
        {
            if (payload.IsEmpty || Volatile.Read(ref _localClosed) != 0)
            {
                return;
            }

            try
            {
                while (await _inboundChannel.Writer.WaitToWriteAsync(tunnelToken).ConfigureAwait(false))
                {
                    if (_inboundChannel.Writer.TryWrite(payload))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (tunnelToken.IsCancellationRequested)
            {
            }
        }

        internal void CompleteInbound()
        {
            _inboundChannel.Writer.TryComplete();
        }

        internal void OnRemoteDisconnect()
        {
            Volatile.Write(ref _remoteDisconnected, 1);
            _connectTcs.TrySetResult(MuxConnectStatus.GeneralFailure);
            // Complete the channel WITHOUT draining so any already-queued DATA frames still flush to the local client.
            _inboundChannel.Writer.TryComplete();
        }

        internal void OnTunnelFaulted(Exception? error)
        {
            Volatile.Write(ref _remoteDisconnected, 1);
            var transportError = error as TunnelTransportException
                ?? new TunnelTransportException("Tunnel closed unexpectedly.", error ?? new IOException("Tunnel closed."));
            _connectTcs.TrySetException(transportError);
            _inboundChannel.Writer.TryComplete(error);
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (destination.IsEmpty)
            {
                return 0;
            }

            if (!_pendingRead.IsEmpty)
            {
                return CopyFromPending(destination);
            }

            while (await _inboundChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_inboundChannel.Reader.TryRead(out var chunk))
                {
                    if (chunk.IsEmpty)
                    {
                        continue;
                    }

                    _pendingRead = chunk;
                    return CopyFromPending(destination);
                }
            }

            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int CopyFromPending(Memory<byte> destination)
        {
            int count = Math.Min(_pendingRead.Length, destination.Length);
            _pendingRead.Span[..count].CopyTo(destination.Span);
            _pendingRead = count == _pendingRead.Length ? default : _pendingRead[count..];
            return count;
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteDisconnected) != 0)
            {
                throw new IOException($"Tunnel stream {StreamId} is closed.");
            }

            int offset = 0;
            while (offset < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int chunkLength = Math.Min(buffer.Length - offset, SharkDefaults.MaxDataFramePayloadLength);
                var block = new BlockData
                {
                    Id = StreamId,
                    BlockNumber = _sendSequence++,
                    Type = BlockType.DATA,
                    Data = MemoryMarshal.AsMemory(buffer.Slice(offset, chunkLength))
                };

                await _owner.WriteStreamBlockAsync(block).ConfigureAwait(false);
                offset += chunkLength;
            }
        }

        public async ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _writesCompleted, 1) != 0)
            {
                return;
            }

            if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteDisconnected) != 0 || !_owner.CanRead)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await _owner.SendHalfCloseAsync(StreamId, CancellationToken.None).ConfigureAwait(false);
        }

        public async ValueTask<int> ReadDatagramAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (await _inboundChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_inboundChannel.Reader.TryRead(out var datagram))
                {
                    if (datagram.IsEmpty)
                    {
                        continue;
                    }

                    if (datagram.Length > destination.Length)
                    {
                        continue;
                    }

                    datagram.Span.CopyTo(destination.Span);
                    return datagram.Length;
                }
            }

            return 0;
        }

        public async ValueTask WriteDatagramAsync(ReadOnlyMemory<byte> udpPackBytes, CancellationToken cancellationToken = default)
        {
            if (udpPackBytes.IsEmpty)
            {
                return;
            }

            if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteDisconnected) != 0)
            {
                throw new IOException($"UDP tunnel stream {StreamId} is closed.");
            }

            if (udpPackBytes.Length > SharkDefaults.MaximumBlockLength - 64)
            {
                throw new SharkException($"UDP datagram ({udpPackBytes.Length} bytes) exceeds maximum tunnel frame size.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            var block = new BlockData
            {
                Id = StreamId,
                BlockNumber = _sendSequence++,
                Type = BlockType.DATA,
                Data = MemoryMarshal.AsMemory(udpPackBytes)
            };

            await _owner.WriteStreamBlockAsync(block).ConfigureAwait(false);
        }

        public void Abort()
        {
            CloseLocal(sendDisconnect: true);
        }

        public ValueTask DisposeAsync()
        {
            CloseLocal(sendDisconnect: true);
            return ValueTask.CompletedTask;
        }

        internal void CloseLocal(bool sendDisconnect)
        {
            if (Interlocked.Exchange(ref _localClosed, 1) != 0)
            {
                return;
            }

            _inboundChannel.Writer.TryComplete();
            while (_inboundChannel.Reader.TryRead(out _))
            {
            }

            _pendingRead = default;

            bool notifyServer = sendDisconnect && Volatile.Read(ref _remoteDisconnected) == 0;
            _owner.UnregisterStream(StreamId, notifyServer);
        }
    }
}
