using Microsoft.Extensions.Logging;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Server.Net.Internal;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Shark.Server
{
    public static class LoopManager
    {
        private const int TcpBufferSize = SharkDefaults.MaxDataFramePayloadLength;
        private const int PerStreamChannelCapacity = 64;

        private static readonly JsonSerializerOptions HostJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private enum StreamItemKind : byte
        {
            Data = 0,
            HalfClose = 1
        }

        private readonly record struct StreamItem(StreamItemKind Kind, ReadOnlyMemory<byte> Payload);

        public static async Task RunSharkLoop(this ISharkClient client)
        {
            ArgumentNullException.ThrowIfNull(client);

            var lifetimeToken = client is Net.SharkClient sc ? sc.InternalLifetimeToken : CancellationToken.None;
            var operationTimeout = client is Net.SharkClient sc2 ? sc2.InternalOperationTimeout : SharkDefaults.MaxWaitTime;
            var registry = new StreamRegistry();

            try
            {
                // If a secure 0-RTT handshake piggybacked an initial CONNECT target, dispatch it immediately
                // so CONNECTED/CONNECT_FAILED ships in the same first flight right after SERVER_HELLO!
                if (client is DefaultSharkClient tcpClient
                    && tcpClient.TryDequeueZeroRttConnect(out int earlyStreamId, out HostData? earlyHost)
                    && earlyHost is not null)
                {
                    TrackOperation(
                        client,
                        ProcessConnectTargetAsync(client, earlyStreamId, earlyHost, registry, lifetimeToken, operationTimeout));
                }

                while (client.CanRead)
                {
                    BlockData? maybeBlock = await client.ReadBlockAsync(lifetimeToken).ConfigureAwait(false);
                    if (maybeBlock is null)
                    {
                        break;
                    }

                    var block = maybeBlock.Value;
                    switch (block.Type)
                    {
                        case BlockType.CONNECT:
                            TrackOperation(client, ProcessConnectBlockAsync(client, block, registry, lifetimeToken, operationTimeout));
                            break;

                        case BlockType.DATA:
                            if (registry.TryGetStream(block.Id, out var dataSession))
                            {
                                await dataSession.EnqueueAsync(
                                    new StreamItem(StreamItemKind.Data, block.Data),
                                    lifetimeToken).ConfigureAwait(false);
                            }
                            break;

                        case BlockType.HALF_CLOSE:
                            if (registry.TryGetStream(block.Id, out var halfCloseSession))
                            {
                                await halfCloseSession.EnqueueAsync(
                                    new StreamItem(StreamItemKind.HalfClose, ReadOnlyMemory<byte>.Empty),
                                    lifetimeToken).ConfigureAwait(false);
                            }
                            break;

                        case BlockType.DISCONNECT:
                            HandleDisconnectBlock(client, block, registry);
                            break;

                        case BlockType.PING:
                            if (block.Flags == 0 && client.CanRead)
                            {
                                var pong = new BlockData
                                {
                                    Id = block.Id,
                                    Flags = 1,
                                    Type = BlockType.PING
                                };
                                TrackOperation(client, client.WriteBlockAsync(pong, lifetimeToken));
                            }
                            break;

                        default:
                            throw new SharkException(
                                $"Unexpected post-authentication block type 0x{block.Type:X2} on client {client.Id}.");
                    }
                }
            }
            catch (OperationCanceledException) when (!client.CanRead)
            {
            }
            catch (Exception ex)
            {
                if (client.CanRead)
                {
                    client.Logger.LogError(ex, "Shark loop errored on client {Id}", client.Id);
                }

                if (client is Net.SharkClient serverClient)
                {
                    serverClient.AbortConnection();
                }
            }
            finally
            {
                registry.AbortAll();
            }
        }

        private static void HandleDisconnectBlock(ISharkClient client, BlockData block, StreamRegistry registry)
        {
            List<int>? ids;
            if (!block.Data.IsEmpty)
            {
                try
                {
                    ids = JsonSerializer.Deserialize<List<int>>(block.Data.Span);
                }
                catch (JsonException ex)
                {
                    throw new SharkException("Malformed DISCONNECT block payload.", ex);
                }
            }
            else if (block.Id > 0)
            {
                ids = [block.Id];
            }
            else
            {
                ids = null;
            }

            if (ids is null || ids.Count == 0)
            {
                return;
            }

            foreach (var id in ids)
            {
                registry.CancelPendingConnect(id);

                if (registry.TryGetStream(id, out var session))
                {
                    // Graceful disconnect: complete channel writer so all previously queued DATA frames
                    // drain to the remote socket BEFORE it is closed and disposed.
                    session.RequestPeerDisconnect();
                    if (client.Logger.IsEnabled(LogLevel.Debug))
                    {
                        client.Logger.LogDebug("Peer requested disconnect for stream {StreamId} on client {ClientId}", id, client.Id);
                    }
                }
                else if (client is Net.SharkClient serverClient
                    && serverClient.TryRemoveRemoteClientSilent(id, out var strayRemote))
                {
                    strayRemote?.Dispose();
                }
            }
        }

        private static Task ProcessConnectBlockAsync(
            ISharkClient client,
            BlockData block,
            StreamRegistry registry,
            CancellationToken lifetimeToken,
            TimeSpan operationTimeout)
        {
            HostData? host;
            try
            {
                if (block.Id <= 0)
                {
                    throw new SharkException($"CONNECT request has invalid stream id {block.Id}.");
                }

                host = JsonSerializer.Deserialize<HostData>(block.Data.Span, HostJsonOptions);
                if (host is null)
                {
                    throw new SharkException("Remote host data is null.");
                }

                host.Validate();
            }
            catch (Exception ex)
            {
                client.Logger.LogWarning(ex, "Invalid CONNECT request for stream {StreamId} on client {ClientId}", block.Id, client.Id);
                return SendConnectFailedAsync(client, block.Id, lifetimeToken);
            }

            return ProcessConnectTargetAsync(client, block.Id, host, registry, lifetimeToken, operationTimeout);
        }

        private static async Task SendConnectFailedAsync(ISharkClient client, int streamId, CancellationToken lifetimeToken)
        {
            var response = new BlockData
            {
                Type = BlockType.CONNECT_FAILED,
                Id = streamId
            };
            try
            {
                await client.WriteBlockAsync(response, lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (client.CanRead)
                {
                    client.Logger.LogError(ex, "Failed to send CONNECT_FAILED for stream {StreamId}", streamId);
                }

                if (client is Net.SharkClient serverClient)
                {
                    serverClient.AbortConnection();
                }
                else
                {
                    client.Dispose();
                }
            }
        }

        private static async Task ProcessConnectTargetAsync(
            ISharkClient client,
            int streamId,
            HostData host,
            StreamRegistry registry,
            CancellationToken lifetimeToken,
            TimeSpan operationTimeout)
        {
            ISocketClient? remote = null;
            bool isUdp = host.IsUdp;
            var response = new BlockData
            {
                Type = BlockType.CONNECTED,
                Id = streamId
            };

            CancellationTokenSource? pendingCts = null;
            try
            {
                host.Validate();

                if (client.Logger.IsEnabled(LogLevel.Information))
                {
                    client.Logger.LogInformation("Process connect stream {StreamId} -> {Target}", streamId, host);
                }

                pendingCts = registry.RegisterPendingConnect(streamId, lifetimeToken);
                remote = await client.ConnectToAsync(
                    streamId,
                    host.Address,
                    host.Port,
                    host.Type,
                    pendingCts.Token).ConfigureAwait(false);

                if (client.Logger.IsEnabled(LogLevel.Information))
                {
                    client.Logger.LogInformation("Connected stream {StreamId} -> {Target}", streamId, host);
                }
            }
            catch (OperationCanceledException) when (pendingCts is not null && pendingCts.IsCancellationRequested && !lifetimeToken.IsCancellationRequested)
            {
                CleanupFailedConnect(client, remote);
                registry.CompletePendingConnect(streamId, pendingCts);
                return;
            }
            catch (Exception ex)
            {
                client.Logger.LogWarning(ex, "Connect failed for stream {StreamId} -> {Target} on client {ClientId}", streamId, host, client.Id);
                response.Type = BlockType.CONNECT_FAILED;
                CleanupFailedConnect(client, remote);
                remote = null;
            }

            bool peerCancelledConnect = pendingCts is not null && pendingCts.IsCancellationRequested && !lifetimeToken.IsCancellationRequested;
            if (pendingCts is not null)
            {
                registry.CompletePendingConnect(streamId, pendingCts);
            }

            if (peerCancelledConnect)
            {
                CleanupFailedConnect(client, remote);
                return;
            }

            StreamSession? session = null;
            if (response.Type == BlockType.CONNECTED && remote is not null)
            {
                session = new StreamSession(streamId, client, remote, isUdp, registry, lifetimeToken, operationTimeout);
                if (!registry.TryAddStream(session))
                {
                    session.AbortWithoutNotify();
                    session.ReleaseLifetimeRef();
                    response.Type = BlockType.CONNECT_FAILED;
                    session = null;
                    remote = null;
                }
                else
                {
                    // Start writer loop BEFORE sending CONNECTED so any immediate DATA/HALF_CLOSE frames have an active consumer.
                    session.AddLoopRef();
                    TrackOperation(client, session.RunWriteLoopAsync());
                }
            }

            try
            {
                await client.WriteBlockAsync(response, lifetimeToken).ConfigureAwait(false);
                if (session is not null)
                {
                    var activeSession = session;
                    session = null;
                    activeSession.AddLoopRef();
                    TrackOperation(client, activeSession.RunReadLoopAsync());
                    activeSession.ReleaseLifetimeRef();
                }
            }
            catch (Exception ex)
            {
                if (client.CanRead)
                {
                    client.Logger.LogError(ex, "Failed to send connect response for stream {StreamId}", streamId);
                }

                if (session is not null)
                {
                    session.AbortWithoutNotify();
                    session.ReleaseLifetimeRef();
                }
                else
                {
                    CleanupFailedConnect(client, remote);
                }

                if (client is Net.SharkClient serverClient)
                {
                    serverClient.AbortConnection();
                }
                else
                {
                    client.Dispose();
                }
            }
        }

        private static void CleanupFailedConnect(ISharkClient client, ISocketClient? remote)
        {
            if (remote is null)
            {
                return;
            }

            if (client is Net.SharkClient serverClient)
            {
                serverClient.TryRemoveRemoteClientSilent(remote.Id, out _);
            }
            else
            {
                client.RemoteClients.Remove(remote.Id);
            }

            remote.Dispose();
        }

        private static void TrackOperation(ISharkClient client, Task operation)
        {
            if (client is Net.SharkClient serverClient)
            {
                serverClient.TrackOperation(operation);
                return;
            }

            _ = ObserveFallbackOperation(client, operation);
        }

        private static async Task ObserveFallbackOperation(ISharkClient client, Task operation)
        {
            try
            {
                await operation.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (client.CanRead)
                {
                    client.Logger.LogError(ex, "Untracked shark operation failed");
                }
            }
        }

        private sealed class StreamRegistry
        {
            private readonly ConcurrentDictionary<int, StreamSession> _streams = new();
            private readonly ConcurrentDictionary<int, CancellationTokenSource> _pendingConnects = new();

            public bool TryGetStream(int id, out StreamSession session)
                => _streams.TryGetValue(id, out session!);

            public bool TryAddStream(StreamSession session)
                => _streams.TryAdd(session.Id, session);

            public void RemoveStream(int id, StreamSession session)
                => _streams.TryRemove(new KeyValuePair<int, StreamSession>(id, session));

            public CancellationTokenSource RegisterPendingConnect(int id, CancellationToken lifetimeToken)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                if (!_pendingConnects.TryAdd(id, cts))
                {
                    cts.Dispose();
                    throw new SharkException($"A connect request for stream {id} is already in progress.");
                }
                return cts;
            }

            public void CancelPendingConnect(int id)
            {
                if (_pendingConnects.TryGetValue(id, out var cts))
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            public void CompletePendingConnect(int id, CancellationTokenSource cts)
            {
                _pendingConnects.TryRemove(new KeyValuePair<int, CancellationTokenSource>(id, cts));
                cts.Dispose();
            }

            public void AbortAll()
            {
                foreach (var pair in _pendingConnects)
                {
                    try
                    {
                        pair.Value.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                foreach (var pair in _streams)
                {
                    pair.Value.AbortWithoutNotify();
                }

                _streams.Clear();
            }
        }

        private sealed class StreamSession
        {
            private readonly ISharkClient _client;
            private readonly ISocketClient _remote;
            private readonly bool _isUdp;
            private readonly StreamRegistry _registry;
            private readonly TimeSpan _operationTimeout;
            private readonly CancellationTokenSource _streamCts;
            private readonly CancellationTokenSource _remoteHalfClosedCts = new();
            private readonly Channel<StreamItem> _inboundChannel;

            private int _clientHalfClosed;
            private int _remoteHalfClosed;
            private int _peerRequestedDisconnect;
            private int _closed;
            private int _lifetimeRefs = 1; // Held by ProcessConnectTargetAsync until loops are started.

            public int Id { get; }

            public void AddLoopRef() => Interlocked.Increment(ref _lifetimeRefs);

            public void ReleaseLifetimeRef()
            {
                if (Interlocked.Decrement(ref _lifetimeRefs) == 0)
                {
                    _streamCts.Dispose();
                    _remoteHalfClosedCts.Dispose();
                }
            }

            public StreamSession(
                int id,
                ISharkClient client,
                ISocketClient remote,
                bool isUdp,
                StreamRegistry registry,
                CancellationToken lifetimeToken,
                TimeSpan operationTimeout)
            {
                Id = id;
                _client = client;
                _remote = remote;
                _isUdp = isUdp;
                _registry = registry;
                _operationTimeout = operationTimeout;
                _streamCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                _inboundChannel = Channel.CreateBounded<StreamItem>(new BoundedChannelOptions(PerStreamChannelCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = true
                });
            }

            public async ValueTask EnqueueAsync(StreamItem item, CancellationToken tunnelLifetimeToken)
            {
                if (Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                try
                {
                    // Wait using _streamCts.Token (already linked to tunnelLifetimeToken):
                    // if ONLY this stream closes while backpressured, we catch and return without killing the tunnel.
                    await _inboundChannel.Writer.WriteAsync(item, _streamCts.Token).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (OperationCanceledException) when (!tunnelLifetimeToken.IsCancellationRequested)
                {
                }
            }

            public void RequestPeerDisconnect()
            {
                Volatile.Write(ref _peerRequestedDisconnect, 1);
                // Complete the writer without blocking so RunWriteLoopAsync drains all previously queued DATA frames first.
                _inboundChannel.Writer.TryComplete();
            }

            public void AbortWithoutNotify()
            {
                Volatile.Write(ref _peerRequestedDisconnect, 1);
                Cleanup(notifyPeer: false);
            }

            public async Task RunWriteLoopAsync()
            {
                try
                {
                    var reader = _inboundChannel.Reader;
                    while (await WaitToReadNextAsync().ConfigureAwait(false))
                    {
                        while (reader.TryRead(out var item))
                        {
                            if (item.Kind == StreamItemKind.Data)
                            {
                                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_streamCts.Token);
                                writeCts.CancelAfter(_operationTimeout);
                                await _remote.WriteAsync(item.Payload, writeCts.Token).ConfigureAwait(false);
                            }
                            else if (item.Kind == StreamItemKind.HalfClose)
                            {
                                _remote.ShutdownSend();
                                Interlocked.Exchange(ref _clientHalfClosed, 1);
                                if (Volatile.Read(ref _remoteHalfClosed) != 0)
                                {
                                    // Both directions have now sent FIN; stream is complete.
                                    Cleanup(notifyPeer: true);
                                    return;
                                }
                            }
                        }
                    }

                    // Channel drained and completed (graceful disconnect or half-close grace timeout).
                    Cleanup(notifyPeer: Volatile.Read(ref _peerRequestedDisconnect) == 0);
                }
                catch (OperationCanceledException) when (_streamCts.IsCancellationRequested)
                {
                    Cleanup(notifyPeer: false);
                }
                catch (Exception ex)
                {
                    if (_client.CanRead && Volatile.Read(ref _closed) == 0)
                    {
                        _client.Logger.LogWarning(ex, "Remote write failed for stream {StreamId}; closing stream", Id);
                    }
                    Cleanup(notifyPeer: true);
                }
                finally
                {
                    ReleaseLifetimeRef();
                }
            }

            public async Task RunReadLoopAsync()
            {
                int capacity = _isUdp ? UdpSocketClient.ReceiveBufferSize : TcpBufferSize;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
                int blockNumber = 0;

                try
                {
                    while (_client.CanRead && !_remote.Disposed && !_streamCts.IsCancellationRequested)
                    {
                        int read = await _remote.ReadAsync(buffer.AsMemory(0, capacity), _streamCts.Token)
                            .ConfigureAwait(false);

                        if (read == 0)
                        {
                            if (_isUdp)
                            {
                                Cleanup(notifyPeer: true);
                                return;
                            }

                            if (_client.CanRead)
                            {
                                await _client.SendHalfCloseAsync(Id, _streamCts.Token).ConfigureAwait(false);
                            }

                            Interlocked.Exchange(ref _remoteHalfClosed, 1);
                            if (Volatile.Read(ref _clientHalfClosed) != 0)
                            {
                                // Client already sent HALF_CLOSE; complete writer so any remaining queued items finish and tear down.
                                _inboundChannel.Writer.TryComplete();
                            }
                            else
                            {
                                // Wake RunWriteLoopAsync so it starts enforcing half-close grace timeout.
                                try
                                {
                                    _remoteHalfClosedCts.Cancel();
                                }
                                catch (ObjectDisposedException)
                                {
                                }
                            }

                            if (_remote.Logger.IsEnabled(LogLevel.Debug))
                            {
                                _remote.Logger.LogDebug("Remote stream {StreamId} reached clean EOF (HALF_CLOSE sent)", Id);
                            }
                            return;
                        }

                        var block = new BlockData
                        {
                            Id = Id,
                            Data = buffer.AsMemory(0, read),
                            BlockNumber = blockNumber++,
                            Type = BlockType.DATA
                        };

                        await _client.WriteBlockAsync(block, _streamCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (_streamCts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (_client.CanRead && Volatile.Read(ref _closed) == 0)
                    {
                        _client.Logger.LogWarning(ex, "Remote read failed for stream {StreamId}; closing stream", Id);
                    }
                    Cleanup(notifyPeer: true);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    ReleaseLifetimeRef();
                }
            }

            private async ValueTask<bool> WaitToReadNextAsync()
            {
                while (true)
                {
                    if (Volatile.Read(ref _remoteHalfClosed) == 0)
                    {
                        using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(
                            _streamCts.Token,
                            _remoteHalfClosedCts.Token);
                        try
                        {
                            return await _inboundChannel.Reader.WaitToReadAsync(wakeCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!_streamCts.IsCancellationRequested && _remoteHalfClosedCts.IsCancellationRequested)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(_streamCts.Token);
                        graceCts.CancelAfter(_operationTimeout);
                        try
                        {
                            return await _inboundChannel.Reader.WaitToReadAsync(graceCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!_streamCts.IsCancellationRequested)
                        {
                            return false;
                        }
                    }
                }
            }

            private void Cleanup(bool notifyPeer)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0)
                {
                    return;
                }

                _registry.RemoveStream(Id, this);
                _inboundChannel.Writer.TryComplete();

                try
                {
                    _streamCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                bool shouldNotify = notifyPeer && Volatile.Read(ref _peerRequestedDisconnect) == 0 && _client.CanRead;
                if (_client is Net.SharkClient serverClient)
                {
                    bool removed = serverClient.TryRemoveRemoteClientSilent(Id, out _);
                    if (removed && shouldNotify)
                    {
                        serverClient.EnqueueDisconnectNotification(Id);
                    }
                }
                else if (shouldNotify)
                {
                    _client.RemoveRemoteClient(Id);
                }
                else
                {
                    _client.RemoteClients.Remove(Id);
                }

                try
                {
                    _remote.Dispose();
                }
                catch (Exception ex)
                {
                    _client.Logger.LogWarning(ex, "Failed to dispose remote client {StreamId}", Id);
                }
            }
        }
    }
}
