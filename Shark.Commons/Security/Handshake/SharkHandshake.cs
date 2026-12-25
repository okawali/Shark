using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Utils;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Security.Handshake
{
    /// <summary>
    /// Handle returned by <see cref="SharkHandshake.BeginClientZeroRttAsync"/> allowing native-multiplexed
    /// transports (such as QUIC) to transmit <c>CLIENT_HELLO</c> (0-RTT) on Control Stream 0, immediately open
    /// proxy Data Stream 4 in the same flight, and concurrently await <see cref="CompleteAsync"/>.
    /// </summary>
    public sealed class PendingClientHandshake : IDisposable
    {
        private readonly Stream _stream;
        private readonly IAuthenticator _authenticator;
        private readonly IKeyMaterialDeriver _keyMaterialDeriver;
        private readonly string _normalizedCipher;
        private readonly string _normalizedAuth;
        private readonly int _cipherKeySize;
        private readonly int _cipherNonceSize;
        private readonly ReadOnlyMemory<byte> _channelBinding;
        private readonly byte[] _clientNonce;
        private readonly byte[] _clientSpki;
        private readonly ZeroRttMode _zeroRttMode;
        private readonly uint _clientTicketKeyId;
        private readonly ClientZeroRttSessionCache? _zeroRttCache;
        private readonly string? _serverCacheKey;
        private ECDiffieHellman? _clientEcdh;
        private bool _completed;

        public int RequestedSessionId { get; }
        public bool SentZeroRtt => _zeroRttMode != ZeroRttMode.None;
        public ZeroRttMode ZeroRttMode => _zeroRttMode;

        internal PendingClientHandshake(
            Stream stream,
            int requestedSessionId,
            IAuthenticator authenticator,
            IKeyMaterialDeriver keyMaterialDeriver,
            string normalizedCipher,
            string normalizedAuth,
            int cipherKeySize,
            int cipherNonceSize,
            ReadOnlyMemory<byte> channelBinding,
            byte[] clientNonce,
            ECDiffieHellman clientEcdh,
            byte[] clientSpki,
            ZeroRttMode zeroRttMode,
            uint clientTicketKeyId,
            ClientZeroRttSessionCache? zeroRttCache,
            string? serverCacheKey)
        {
            _stream = stream;
            RequestedSessionId = requestedSessionId;
            _authenticator = authenticator;
            _keyMaterialDeriver = keyMaterialDeriver;
            _normalizedCipher = normalizedCipher;
            _normalizedAuth = normalizedAuth;
            _cipherKeySize = cipherKeySize;
            _cipherNonceSize = cipherNonceSize;
            _channelBinding = channelBinding;
            _clientNonce = clientNonce;
            _clientEcdh = clientEcdh;
            _clientSpki = clientSpki;
            _zeroRttMode = zeroRttMode;
            _clientTicketKeyId = clientTicketKeyId;
            _zeroRttCache = zeroRttCache;
            _serverCacheKey = serverCacheKey;
        }

        public async Task<SharkHandshakeResult> CompleteAsync(CancellationToken cancellationToken = default)
        {
            if (_completed)
            {
                throw new InvalidOperationException("This client handshake has already been completed.");
            }

            _completed = true;
            using var clientEcdh = _clientEcdh ?? throw new ObjectDisposedException(nameof(PendingClientHandshake));
            _clientEcdh = null;

            return await SharkHandshake.CompleteClientAsyncCore(
                _stream,
                _authenticator,
                _keyMaterialDeriver,
                _normalizedCipher,
                _normalizedAuth,
                _cipherKeySize,
                _cipherNonceSize,
                _channelBinding,
                _clientNonce,
                clientEcdh,
                _clientSpki,
                _zeroRttMode,
                _clientTicketKeyId,
                _zeroRttCache,
                _serverCacheKey,
                cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _clientEcdh?.Dispose();
            _clientEcdh = null;
        }
    }

    /// <summary>
    /// Transport-agnostic Shark v9 mutual handshake engine (ECDH P-256 + HKDF/Scrypt + HMAC-SHA256)
    /// supporting both 1-RTT and secure anti-replay 0-RTT (PSK cold-start + rotating semi-static ticket mode)
    /// across TCP, QUIC, and any future <see cref="Net.Transport.ITransport"/> plugin.
    /// </summary>
    public static class SharkHandshake
    {
        private const string P256Oid = "1.2.840.10045.3.1.7";

        private static readonly byte[] ProtocolLabel = Encoding.UTF8.GetBytes("shark-v9-handshake");
        private static readonly byte[] ZeroRttPskLabel = Encoding.UTF8.GetBytes("shark-v9-0rtt-psk");
        private static readonly byte[] ZeroRttTicketLabel = Encoding.UTF8.GetBytes("shark-v9-0rtt-ticket");
        private static readonly byte[] ServerAuthKeyInfo = Encoding.UTF8.GetBytes("shark-v9-server-auth");
        private static readonly byte[] ClientAuthKeyInfo = Encoding.UTF8.GetBytes("shark-v9-client-auth");
        private static readonly byte[] ClientToServerKeyInfo = Encoding.UTF8.GetBytes("shark-v9-c2s-key");
        private static readonly byte[] ClientToServerIvInfo = Encoding.UTF8.GetBytes("shark-v9-c2s-iv");
        private static readonly byte[] ServerToClientKeyInfo = Encoding.UTF8.GetBytes("shark-v9-s2c-key");
        private static readonly byte[] ServerToClientIvInfo = Encoding.UTF8.GetBytes("shark-v9-s2c-iv");

        /// <summary>
        /// Returns <c>true</c> if the client has sufficient key material (either a configured PSK authenticator
        /// or a cached server semi-static 0-RTT ticket) to attempt a 0-RTT handshake.
        /// </summary>
        public static bool CanAttemptZeroRtt(
            IAuthenticator authenticator,
            ClientZeroRttSessionCache? zeroRttCache = null,
            string? serverCacheKey = null)
        {
            ArgumentNullException.ThrowIfNull(authenticator);

            if (authenticator.RequiresAuthentication && !authenticator.GetPreSharedKey().IsEmpty)
            {
                return true;
            }

            return zeroRttCache is not null
                && !string.IsNullOrWhiteSpace(serverCacheKey)
                && zeroRttCache.TryGet(serverCacheKey, out _, out _);
        }

        /// <summary>
        /// Executes the complete client-side Shark v9 handshake (1-RTT or 0-RTT with transparent 1-RTT fallback).
        /// Ideal for single-stream framed transports (TCP <c>FastConnectAsync</c> or <c>AuthAsync</c>).
        /// </summary>
        public static async Task<SharkHandshakeResult> ExecuteClientAsync(
            Stream stream,
            int requestedSessionId,
            IAuthenticator authenticator,
            IKeyMaterialDeriver keyMaterialDeriver,
            string cipherName,
            int cipherKeySize = 32,
            int cipherNonceSize = TunnelCipherSession.NonceSize,
            ReadOnlyMemory<byte> channelBinding = default,
            bool enableZeroRtt = false,
            ReadOnlyMemory<byte> earlyData = default,
            Func<ISymmetricCipher>? cipherFactory = null,
            ClientZeroRttSessionCache? zeroRttCache = null,
            string? serverCacheKey = null,
            TimeProvider? timeProvider = null,
            CancellationToken cancellationToken = default)
        {
            using var pending = await BeginClientZeroRttAsync(
                stream,
                requestedSessionId,
                authenticator,
                keyMaterialDeriver,
                cipherName,
                cipherKeySize,
                cipherNonceSize,
                channelBinding,
                enableZeroRtt,
                earlyData,
                cipherFactory,
                zeroRttCache,
                serverCacheKey,
                timeProvider,
                cancellationToken).ConfigureAwait(false);

            return await pending.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends the client's <c>CLIENT_HELLO</c> (including 0-RTT authenticated early payload when enabled and
        /// possible) and immediately returns a <see cref="PendingClientHandshake"/> so native-multiplexed
        /// transports (QUIC) can open initial proxy data streams in the same first flight before awaiting
        /// <see cref="PendingClientHandshake.CompleteAsync"/>.
        /// </summary>
        public static async Task<PendingClientHandshake> BeginClientZeroRttAsync(
            Stream stream,
            int requestedSessionId,
            IAuthenticator authenticator,
            IKeyMaterialDeriver keyMaterialDeriver,
            string cipherName,
            int cipherKeySize = 32,
            int cipherNonceSize = TunnelCipherSession.NonceSize,
            ReadOnlyMemory<byte> channelBinding = default,
            bool enableZeroRtt = true,
            ReadOnlyMemory<byte> earlyData = default,
            Func<ISymmetricCipher>? cipherFactory = null,
            ClientZeroRttSessionCache? zeroRttCache = null,
            string? serverCacheKey = null,
            TimeProvider? timeProvider = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(authenticator);
            ArgumentNullException.ThrowIfNull(keyMaterialDeriver);
            ArgumentException.ThrowIfNullOrWhiteSpace(cipherName);

            ValidateCipherParameters(cipherKeySize, cipherNonceSize);

            int sessionId = requestedSessionId > 0 ? requestedSessionId : RandomIdGenerator.NewId();
            string normalizedCipher = cipherName.Trim().ToLowerInvariant();
            string normalizedAuth = authenticator.Name.Trim().ToLowerInvariant();

            byte[] clientNonce = GC.AllocateUninitializedArray<byte>(HandshakeCodec.NonceSize);
            RandomNumberGenerator.Fill(clientNonce);

            var clientEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                byte[] clientSpki = clientEcdh.ExportSubjectPublicKeyInfo();
                var psk = authenticator.GetPreSharedKey();

                ZeroRttMode zeroRttMode = ZeroRttMode.None;
                uint ticketKeyId = 0;
                byte[]? earlyCiphertext = null;

                if (enableZeroRtt && cipherFactory is not null)
                {
                    uint cachedKeyId = 0;
                    byte[] cachedServerSpki = [];
                    bool hasCachedTicket = zeroRttCache is not null
                        && !string.IsNullOrWhiteSpace(serverCacheKey)
                        && zeroRttCache.TryGet(serverCacheKey, out cachedKeyId, out cachedServerSpki);

                    if (hasCachedTicket)
                    {
                        zeroRttMode = ZeroRttMode.Ticket;
                        ticketKeyId = cachedKeyId;
                        earlyCiphertext = EncryptZeroRttPayload(
                            cipherFactory,
                            keyMaterialDeriver,
                            ZeroRttMode.Ticket,
                            clientNonce,
                            normalizedCipher,
                            normalizedAuth,
                            clientSpki,
                            ticketKeyId,
                            channelBinding.Span,
                            clientEcdh,
                            cachedServerSpki,
                            psk.Span,
                            earlyData.Span,
                            (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds());
                    }
                    else if (authenticator.RequiresAuthentication && !psk.IsEmpty)
                    {
                        zeroRttMode = ZeroRttMode.Psk;
                        ticketKeyId = 0;
                        earlyCiphertext = EncryptZeroRttPayload(
                            cipherFactory,
                            keyMaterialDeriver,
                            ZeroRttMode.Psk,
                            clientNonce,
                            normalizedCipher,
                            normalizedAuth,
                            clientSpki,
                            ticketKeyId,
                            channelBinding.Span,
                            clientEcdh,
                            serverStaticSpki: default,
                            psk.Span,
                            earlyData.Span,
                            (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds());
                    }
                }

                byte[] clientHelloPayload = HandshakeCodec.EncodeClientHello(
                    clientNonce,
                    normalizedCipher,
                    normalizedAuth,
                    clientSpki,
                    zeroRttMode,
                    ticketKeyId,
                    earlyCiphertext);

                var clientHelloBlock = new BlockData
                {
                    Id = sessionId,
                    Type = BlockType.CLIENT_HELLO,
                    Data = clientHelloPayload
                };
                await SharkFrameIO.WriteUnencryptedBlockAsync(stream, clientHelloBlock, cancellationToken).ConfigureAwait(false);

                return new PendingClientHandshake(
                    stream,
                    sessionId,
                    authenticator,
                    keyMaterialDeriver,
                    normalizedCipher,
                    normalizedAuth,
                    cipherKeySize,
                    cipherNonceSize,
                    channelBinding,
                    clientNonce,
                    clientEcdh,
                    clientSpki,
                    zeroRttMode,
                    ticketKeyId,
                    zeroRttCache,
                    serverCacheKey);
            }
            catch
            {
                clientEcdh.Dispose();
                throw;
            }
        }

        internal static async Task<SharkHandshakeResult> CompleteClientAsyncCore(
            Stream stream,
            IAuthenticator authenticator,
            IKeyMaterialDeriver keyMaterialDeriver,
            string normalizedCipher,
            string normalizedAuth,
            int cipherKeySize,
            int cipherNonceSize,
            ReadOnlyMemory<byte> channelBinding,
            byte[] clientNonce,
            ECDiffieHellman clientEcdh,
            byte[] clientSpki,
            ZeroRttMode clientZeroRttMode,
            uint clientTicketKeyId,
            ClientZeroRttSessionCache? zeroRttCache,
            string? serverCacheKey,
            CancellationToken cancellationToken)
        {
            var serverBlock = await ReadHandshakeBlockAsync(stream, BlockType.SERVER_HELLO, cancellationToken).ConfigureAwait(false);
            if (!HandshakeCodec.TryDecodeServerHello(serverBlock.Id, serverBlock.Data.Span, out var serverHello))
            {
                throw new AuthenticationException("Received malformed SERVER_HELLO message.");
            }

            if (serverHello.ZeroRttAccepted && clientZeroRttMode == ZeroRttMode.None)
            {
                throw new AuthenticationException("Server set ZeroRttAccepted on a 1-RTT handshake.");
            }

            int negotiatedSessionId = serverHello.SessionId;

            byte[]? ecdhShared = null;
            byte[]? ikm = null;
            byte[] serverAuthKey = new byte[32];
            byte[] clientAuthKey = new byte[32];
            byte[] transcriptHash = new byte[32];
            byte[] expectedServerTag = new byte[HandshakeCodec.AuthTagSize];
            byte[] clientAuthInput = new byte[32 + HandshakeCodec.AuthTagSize];
            byte[] clientAuthTag = new byte[HandshakeCodec.AuthTagSize];

            TunnelSessionKeys? sessionKeys = null;
            try
            {
                using var serverEcdh = ImportPeerP256PublicKey(serverHello.ServerEphemeralPublicKey);
                ecdhShared = DeriveEcdhSharedSecret(clientEcdh, serverEcdh);

                ComputeTranscriptHash(
                    negotiatedSessionId,
                    normalizedCipher,
                    normalizedAuth,
                    clientNonce,
                    clientSpki,
                    clientZeroRttMode,
                    clientTicketKeyId,
                    serverHello.ServerNonce,
                    serverHello.ServerEphemeralPublicKey,
                    serverHello.ZeroRttAccepted,
                    serverHello.TicketKeyId,
                    serverHello.ServerStaticPublicKey,
                    channelBinding.Span,
                    transcriptHash);

                ikm = CombineIkm(ecdhShared, authenticator.GetPreSharedKey().Span);

                sessionKeys = DeriveAllKeys(
                    keyMaterialDeriver,
                    ikm,
                    transcriptHash,
                    cipherKeySize,
                    cipherNonceSize,
                    serverAuthKey,
                    clientAuthKey);

                HMACSHA256.HashData(serverAuthKey, transcriptHash, expectedServerTag);
                if (!CryptographicOperations.FixedTimeEquals(serverHello.ServerAuthTag, expectedServerTag))
                {
                    throw new AuthenticationException("Server authentication failed: invalid SERVER_HELLO MAC.");
                }

                // Cache authenticated server semi-static public key for future 0-RTT connections.
                if (zeroRttCache is not null && !string.IsNullOrWhiteSpace(serverCacheKey))
                {
                    if (serverHello.TicketKeyId != 0 && serverHello.ServerStaticPublicKey.Length > 0)
                    {
                        zeroRttCache.Store(serverCacheKey, serverHello.TicketKeyId, serverHello.ServerStaticPublicKey);
                    }
                    else if (!serverHello.ZeroRttAccepted && clientZeroRttMode == ZeroRttMode.Ticket)
                    {
                        zeroRttCache.Invalidate(serverCacheKey);
                    }
                }

                // Only send CLIENT_FINISH when 0-RTT was NOT accepted (1-RTT mutual completion).
                if (!serverHello.ZeroRttAccepted)
                {
                    transcriptHash.CopyTo(clientAuthInput, 0);
                    serverHello.ServerAuthTag.CopyTo(clientAuthInput, 32);
                    HMACSHA256.HashData(clientAuthKey, clientAuthInput, clientAuthTag);

                    var finishBlock = new BlockData
                    {
                        Id = negotiatedSessionId,
                        Type = BlockType.CLIENT_FINISH,
                        Data = HandshakeCodec.EncodeClientFinish(clientAuthTag)
                    };
                    await SharkFrameIO.WriteUnencryptedBlockAsync(stream, finishBlock, cancellationToken).ConfigureAwait(false);
                }

                var result = new SharkHandshakeResult(
                    negotiatedSessionId,
                    normalizedCipher,
                    normalizedAuth,
                    sessionKeys,
                    zeroRttAccepted: serverHello.ZeroRttAccepted,
                    earlyData: ReadOnlyMemory<byte>.Empty,
                    serverTicketKeyId: serverHello.TicketKeyId,
                    serverStaticPublicKey: serverHello.ServerStaticPublicKey);
                sessionKeys = null;
                return result;
            }
            catch
            {
                sessionKeys?.Dispose();
                throw;
            }
            finally
            {
                if (ecdhShared is not null) CryptographicOperations.ZeroMemory(ecdhShared);
                if (ikm is not null) CryptographicOperations.ZeroMemory(ikm);
                CryptographicOperations.ZeroMemory(serverAuthKey);
                CryptographicOperations.ZeroMemory(clientAuthKey);
                CryptographicOperations.ZeroMemory(clientAuthInput);
            }
        }

        /// <summary>
        /// Executes the server-side Shark v9 handshake (validating 0-RTT with O(1) anti-replay when offered,
        /// falling back transparently to 1-RTT on rotated tickets, and always upgrading ongoing traffic keys
        /// to fresh ephemeral-ephemeral ECDH P-256 forward secrecy).
        /// </summary>
        public static async Task<SharkHandshakeResult> ExecuteServerAsync(
            Stream stream,
            int fallbackSessionId,
            IAuthenticator authenticator,
            IKeyMaterialDeriver keyMaterialDeriver,
            string expectedCipherName,
            int cipherKeySize = 32,
            int cipherNonceSize = TunnelCipherSession.NonceSize,
            ReadOnlyMemory<byte> channelBinding = default,
            Func<ISymmetricCipher>? cipherFactory = null,
            ServerZeroRttTicketManager? ticketManager = null,
            ZeroRttReplayGuard? replayGuard = null,
            Func<int, int>? selectSessionId = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(authenticator);
            ArgumentNullException.ThrowIfNull(keyMaterialDeriver);
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedCipherName);

            ValidateCipherParameters(cipherKeySize, cipherNonceSize);

            string normalizedExpectedCipher = expectedCipherName.Trim().ToLowerInvariant();
            string normalizedExpectedAuth = authenticator.Name.Trim().ToLowerInvariant();

            var clientBlock = await ReadHandshakeBlockAsync(stream, BlockType.CLIENT_HELLO, cancellationToken).ConfigureAwait(false);
            if (!HandshakeCodec.TryDecodeClientHello(clientBlock.Id, clientBlock.Data.Span, out var clientHello))
            {
                throw new AuthenticationException("Received malformed CLIENT_HELLO message.");
            }

            if (!string.Equals(clientHello.CipherName, normalizedExpectedCipher, StringComparison.OrdinalIgnoreCase))
            {
                throw new AuthenticationException(
                    $"Cipher mismatch: client requested '{clientHello.CipherName}', server requires '{normalizedExpectedCipher}'.");
            }

            if (!string.Equals(clientHello.AuthenticatorName, normalizedExpectedAuth, StringComparison.OrdinalIgnoreCase))
            {
                throw new AuthenticationException(
                    $"Authenticator mismatch: client requested '{clientHello.AuthenticatorName}', server requires '{normalizedExpectedAuth}'.");
            }

            int negotiatedSessionId = clientHello.SessionId > 0
                ? (selectSessionId?.Invoke(clientHello.SessionId) ?? clientHello.SessionId)
                : (fallbackSessionId > 0 ? fallbackSessionId : RandomIdGenerator.NewId());

            if (negotiatedSessionId <= 0)
            {
                negotiatedSessionId = RandomIdGenerator.NewId();
            }

            byte[] serverNonce = GC.AllocateUninitializedArray<byte>(HandshakeCodec.NonceSize);
            RandomNumberGenerator.Fill(serverNonce);

            using var serverEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] serverSpki = serverEcdh.ExportSubjectPublicKeyInfo();

            uint advertisedTicketKeyId = 0;
            byte[] advertisedStaticSpki = [];
            if (ticketManager is not null)
            {
                (advertisedTicketKeyId, advertisedStaticSpki) = ticketManager.GetCurrentPublicKey();
            }

            byte[]? ecdhShared = null;
            byte[]? ikm = null;
            byte[] serverAuthKey = new byte[32];
            byte[] clientAuthKey = new byte[32];
            byte[] transcriptHash = new byte[32];
            byte[] serverAuthTag = new byte[HandshakeCodec.AuthTagSize];
            byte[] clientAuthInput = new byte[32 + HandshakeCodec.AuthTagSize];
            byte[] expectedClientTag = new byte[HandshakeCodec.AuthTagSize];

            TunnelSessionKeys? sessionKeys = null;
            try
            {
                using var clientEcdh = ImportPeerP256PublicKey(clientHello.ClientEphemeralPublicKey);
                var psk = authenticator.GetPreSharedKey();

                bool zeroRttAccepted = false;
                byte[] decryptedEarlyData = [];

                if (clientHello.ZeroRttMode != ZeroRttMode.None)
                {
                    (zeroRttAccepted, decryptedEarlyData) = ProcessServerZeroRtt(
                        clientHello,
                        clientEcdh,
                        authenticator,
                        psk.Span,
                        keyMaterialDeriver,
                        normalizedExpectedCipher,
                        normalizedExpectedAuth,
                        channelBinding.Span,
                        cipherFactory,
                        ticketManager,
                        replayGuard);
                }

                ecdhShared = DeriveEcdhSharedSecret(serverEcdh, clientEcdh);

                ComputeTranscriptHash(
                    negotiatedSessionId,
                    normalizedExpectedCipher,
                    normalizedExpectedAuth,
                    clientHello.ClientNonce,
                    clientHello.ClientEphemeralPublicKey,
                    clientHello.ZeroRttMode,
                    clientHello.TicketKeyId,
                    serverNonce,
                    serverSpki,
                    zeroRttAccepted,
                    advertisedTicketKeyId,
                    advertisedStaticSpki,
                    channelBinding.Span,
                    transcriptHash);

                ikm = CombineIkm(ecdhShared, psk.Span);

                sessionKeys = DeriveAllKeys(
                    keyMaterialDeriver,
                    ikm,
                    transcriptHash,
                    cipherKeySize,
                    cipherNonceSize,
                    serverAuthKey,
                    clientAuthKey);

                HMACSHA256.HashData(serverAuthKey, transcriptHash, serverAuthTag);

                var serverHelloBlock = new BlockData
                {
                    Id = negotiatedSessionId,
                    Type = BlockType.SERVER_HELLO,
                    Data = HandshakeCodec.EncodeServerHello(
                        serverNonce,
                        serverSpki,
                        zeroRttAccepted,
                        advertisedTicketKeyId,
                        advertisedStaticSpki,
                        serverAuthTag)
                };
                await SharkFrameIO.WriteUnencryptedBlockAsync(stream, serverHelloBlock, cancellationToken).ConfigureAwait(false);

                // If 0-RTT was NOT accepted, mutual authentication MUST complete via CLIENT_FINISH
                // before the server returns or accepts any proxy CONNECT / data streams.
                if (!zeroRttAccepted)
                {
                    var finishBlock = await ReadHandshakeBlockAsync(stream, BlockType.CLIENT_FINISH, cancellationToken).ConfigureAwait(false);
                    if (!HandshakeCodec.TryDecodeClientFinish(finishBlock.Id, finishBlock.Data.Span, out var clientFinish))
                    {
                        throw new AuthenticationException("Received malformed CLIENT_FINISH message.");
                    }

                    if (clientFinish.SessionId != negotiatedSessionId)
                    {
                        throw new AuthenticationException("CLIENT_FINISH session identifier does not match negotiated session.");
                    }

                    transcriptHash.CopyTo(clientAuthInput, 0);
                    serverAuthTag.CopyTo(clientAuthInput, 32);
                    HMACSHA256.HashData(clientAuthKey, clientAuthInput, expectedClientTag);

                    if (!CryptographicOperations.FixedTimeEquals(clientFinish.ClientAuthTag, expectedClientTag))
                    {
                        throw new AuthenticationException("Client authentication failed: invalid CLIENT_FINISH MAC.");
                    }
                }

                var result = new SharkHandshakeResult(
                    negotiatedSessionId,
                    normalizedExpectedCipher,
                    normalizedExpectedAuth,
                    sessionKeys,
                    zeroRttAccepted: zeroRttAccepted,
                    earlyData: decryptedEarlyData,
                    serverTicketKeyId: advertisedTicketKeyId,
                    serverStaticPublicKey: advertisedStaticSpki);
                sessionKeys = null;
                return result;
            }
            catch
            {
                sessionKeys?.Dispose();
                throw;
            }
            finally
            {
                if (ecdhShared is not null) CryptographicOperations.ZeroMemory(ecdhShared);
                if (ikm is not null) CryptographicOperations.ZeroMemory(ikm);
                CryptographicOperations.ZeroMemory(serverAuthKey);
                CryptographicOperations.ZeroMemory(clientAuthKey);
                CryptographicOperations.ZeroMemory(clientAuthInput);
            }
        }

        private static byte[] EncryptZeroRttPayload(
            Func<ISymmetricCipher> cipherFactory,
            IKeyMaterialDeriver keyMaterialDeriver,
            ZeroRttMode mode,
            ReadOnlySpan<byte> clientNonce,
            string normalizedCipher,
            string normalizedAuth,
            ReadOnlySpan<byte> clientSpki,
            uint ticketKeyId,
            ReadOnlySpan<byte> channelBinding,
            ECDiffieHellman clientEcdh,
            ReadOnlySpan<byte> serverStaticSpki,
            ReadOnlySpan<byte> psk,
            ReadOnlySpan<byte> earlyData,
            long unixTimeMs)
        {
            using var cipher = cipherFactory();
            byte[]? earlyEcdh = null;
            byte[]? earlyIkm = null;
            byte[] earlyKey = new byte[cipher.KeySize];
            byte[] earlyNonce = new byte[cipher.NonceSize];
            byte[] plaintext = new byte[HandshakeCodec.TimestampSize + earlyData.Length];

            try
            {
                if (mode == ZeroRttMode.Ticket)
                {
                    using var serverStatic = ImportPeerP256PublicKey(serverStaticSpki);
                    earlyEcdh = DeriveEcdhSharedSecret(clientEcdh, serverStatic);
                    earlyIkm = CombineIkm(earlyEcdh, psk);
                }
                else
                {
                    if (psk.IsEmpty)
                    {
                        throw new InvalidOperationException("PSK 0-RTT mode requires non-empty pre-shared key.");
                    }
                    earlyIkm = psk.ToArray();
                }

                DeriveZeroRttKeyAndNonce(
                    keyMaterialDeriver,
                    mode,
                    earlyIkm,
                    clientNonce,
                    normalizedCipher,
                    normalizedAuth,
                    channelBinding,
                    earlyKey,
                    earlyNonce);

                byte[] aad = ComputeZeroRttAad(
                    clientNonce,
                    normalizedCipher,
                    normalizedAuth,
                    clientSpki,
                    mode,
                    ticketKeyId,
                    channelBinding);

                BinaryPrimitives.WriteInt64LittleEndian(plaintext.AsSpan(0, HandshakeCodec.TimestampSize), unixTimeMs);
                earlyData.CopyTo(plaintext.AsSpan(HandshakeCodec.TimestampSize));

                cipher.Initialize(earlyKey);
                var ciphertext = new byte[cipher.GetCiphertextLength(plaintext.Length)];
                cipher.Encrypt(plaintext, earlyNonce, aad, ciphertext);
                return ciphertext;
            }
            finally
            {
                if (earlyEcdh is not null) CryptographicOperations.ZeroMemory(earlyEcdh);
                if (earlyIkm is not null) CryptographicOperations.ZeroMemory(earlyIkm);
                CryptographicOperations.ZeroMemory(earlyKey);
                CryptographicOperations.ZeroMemory(earlyNonce);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        private static (bool Accepted, byte[] EarlyData) ProcessServerZeroRtt(
            ClientHelloMessage clientHello,
            ECDiffieHellman clientEcdh,
            IAuthenticator authenticator,
            ReadOnlySpan<byte> psk,
            IKeyMaterialDeriver keyMaterialDeriver,
            string normalizedCipher,
            string normalizedAuth,
            ReadOnlySpan<byte> channelBinding,
            Func<ISymmetricCipher>? cipherFactory,
            ServerZeroRttTicketManager? ticketManager,
            ZeroRttReplayGuard? replayGuard)
        {
            if (clientHello.EarlyCiphertext is null || clientHello.EarlyCiphertext.Length == 0)
            {
                throw new AuthenticationException("0-RTT CLIENT_HELLO is missing early ciphertext.");
            }

            if (cipherFactory is null)
            {
                if (authenticator.RequiresAuthentication && clientHello.ZeroRttMode == ZeroRttMode.Psk)
                {
                    throw new AuthenticationException("Server cannot verify 0-RTT PSK payload without a cipher factory.");
                }
                return (false, []);
            }

            if (clientHello.ZeroRttMode == ZeroRttMode.Psk)
            {
                if (!authenticator.RequiresAuthentication || psk.IsEmpty)
                {
                    return (false, []);
                }
            }

            byte[]? earlyEcdh = null;
            byte[]? earlyIkm = null;
            using var cipher = cipherFactory();
            byte[] earlyKey = new byte[cipher.KeySize];
            byte[] earlyNonce = new byte[cipher.NonceSize];

            try
            {
                if (clientHello.ZeroRttMode == ZeroRttMode.Ticket)
                {
                    // Ticket rotated / server restarted / ticket manager disabled -> graceful 1-RTT fallback.
                    if (ticketManager is null || !ticketManager.TryDeriveSharedSecret(clientHello.TicketKeyId, clientEcdh, out earlyEcdh))
                    {
                        return (false, []);
                    }

                    earlyIkm = CombineIkm(earlyEcdh, psk);
                }
                else
                {
                    earlyIkm = psk.ToArray();
                }

                DeriveZeroRttKeyAndNonce(
                    keyMaterialDeriver,
                    clientHello.ZeroRttMode,
                    earlyIkm,
                    clientHello.ClientNonce,
                    normalizedCipher,
                    normalizedAuth,
                    channelBinding,
                    earlyKey,
                    earlyNonce);

                byte[] aad = ComputeZeroRttAad(
                    clientHello.ClientNonce,
                    normalizedCipher,
                    normalizedAuth,
                    clientHello.ClientEphemeralPublicKey,
                    clientHello.ZeroRttMode,
                    clientHello.TicketKeyId,
                    channelBinding);

                int plaintextLen;
                try
                {
                    plaintextLen = cipher.GetPlaintextLength(clientHello.EarlyCiphertext.Length);
                }
                catch (CryptographicException ex)
                {
                    throw new AuthenticationException("0-RTT ciphertext is truncated or malformed.", ex);
                }

                if (plaintextLen < HandshakeCodec.TimestampSize)
                {
                    throw new AuthenticationException("0-RTT early payload is too short to contain timestamp.");
                }

                byte[] plaintext = new byte[plaintextLen];
                try
                {
                    cipher.Initialize(earlyKey);
                    cipher.Decrypt(clientHello.EarlyCiphertext, earlyNonce, aad, plaintext);
                }
                catch (CryptographicException ex)
                {
                    if (authenticator.RequiresAuthentication)
                    {
                        throw new AuthenticationException("0-RTT authentication failed: invalid credentials or tampered CLIENT_HELLO.", ex);
                    }

                    // Under auth: none, gracefully degrade to 1-RTT if ticket decryption fails.
                    return (false, []);
                }

                long clientTimestampMs = BinaryPrimitives.ReadInt64LittleEndian(plaintext.AsSpan(0, HandshakeCodec.TimestampSize));

                // Anti-replay verification is mandatory for 0-RTT acceptance.
                if (replayGuard is null)
                {
                    return (false, []);
                }

                var replayResult = replayGuard.CheckAndRecord(clientHello.ClientNonce, clientTimestampMs);
                if (replayResult != ZeroRttReplayCheckResult.Accepted)
                {
                    if (authenticator.RequiresAuthentication && clientHello.ZeroRttMode == ZeroRttMode.Psk)
                    {
                        throw new AuthenticationException($"0-RTT PSK handshake rejected ({replayResult}).");
                    }

                    if (authenticator.RequiresAuthentication && replayResult == ZeroRttReplayCheckResult.ReplayDetected)
                    {
                        throw new AuthenticationException("0-RTT replay detected.");
                    }

                    // Clock skew or replay guard full -> gracefully fall back to 1-RTT mutual auth!
                    return (false, []);
                }

                int earlyPayloadLen = plaintextLen - HandshakeCodec.TimestampSize;
                byte[] earlyData = earlyPayloadLen == 0
                    ? []
                    : plaintext.AsSpan(HandshakeCodec.TimestampSize, earlyPayloadLen).ToArray();
                CryptographicOperations.ZeroMemory(plaintext);
                return (true, earlyData);
            }
            finally
            {
                if (earlyEcdh is not null) CryptographicOperations.ZeroMemory(earlyEcdh);
                if (earlyIkm is not null) CryptographicOperations.ZeroMemory(earlyIkm);
                CryptographicOperations.ZeroMemory(earlyKey);
                CryptographicOperations.ZeroMemory(earlyNonce);
            }
        }

        private static void DeriveZeroRttKeyAndNonce(
            IKeyMaterialDeriver deriver,
            ZeroRttMode mode,
            ReadOnlySpan<byte> earlyIkm,
            ReadOnlySpan<byte> clientNonce,
            string normalizedCipher,
            string normalizedAuth,
            ReadOnlySpan<byte> channelBinding,
            Span<byte> keyDest,
            Span<byte> nonceDest)
        {
            byte[] label = mode == ZeroRttMode.Ticket ? ZeroRttTicketLabel : ZeroRttPskLabel;
            byte[] contextHash = new byte[32];
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                Span<byte> lenBuf = stackalloc byte[4];
                AppendLengthPrefixed(hash, label, lenBuf);
                AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedCipher), lenBuf);
                AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedAuth), lenBuf);
                AppendLengthPrefixed(hash, channelBinding, lenBuf);
                hash.GetHashAndReset(contextHash);
            }

            Span<byte> keyInfo = stackalloc byte[33];
            contextHash.CopyTo(keyInfo);
            keyInfo[32] = 0x01;
            deriver.DeriveKey(earlyIkm, clientNonce, keyInfo, keyDest);

            keyInfo[32] = 0x02;
            deriver.DeriveKey(earlyIkm, clientNonce, keyInfo, nonceDest);
        }

        private static byte[] ComputeZeroRttAad(
            ReadOnlySpan<byte> clientNonce,
            string normalizedCipher,
            string normalizedAuth,
            ReadOnlySpan<byte> clientSpki,
            ZeroRttMode mode,
            uint ticketKeyId,
            ReadOnlySpan<byte> channelBinding)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> intBuf = stackalloc byte[4];
            AppendLengthPrefixed(hash, ProtocolLabel, intBuf);
            AppendLengthPrefixed(hash, clientNonce, intBuf);
            AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedCipher), intBuf);
            AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedAuth), intBuf);
            AppendLengthPrefixed(hash, clientSpki, intBuf);
            intBuf[0] = (byte)mode;
            hash.AppendData(intBuf[..1]);
            BinaryPrimitives.WriteUInt32LittleEndian(intBuf, ticketKeyId);
            hash.AppendData(intBuf);
            AppendLengthPrefixed(hash, channelBinding, intBuf);
            return hash.GetHashAndReset();
        }

        private static async Task<BlockData> ReadHandshakeBlockAsync(
            Stream stream,
            byte expectedType,
            CancellationToken cancellationToken)
        {
            BlockData? block;
            try
            {
                block = await SharkFrameIO.ReadRawBlockAsync(
                    stream,
                    SharkDefaults.PreAuthMaximumBlockLength,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SharkException ex)
            {
                throw new AuthenticationException($"Handshake framing error while expecting block type 0x{expectedType:X2}: {ex.Message}", ex);
            }

            if (block is null)
            {
                throw new AuthenticationException($"Connection closed before receiving handshake block type 0x{expectedType:X2}.");
            }

            if (block.Value.Type != expectedType)
            {
                throw new AuthenticationException(
                    $"Unexpected handshake block type 0x{block.Value.Type:X2}; expected 0x{expectedType:X2}.");
            }

            return block.Value;
        }

        private static void ValidateCipherParameters(int cipherKeySize, int cipherNonceSize)
        {
            if (cipherKeySize <= 0 || cipherKeySize > 64)
            {
                throw new ArgumentOutOfRangeException(nameof(cipherKeySize), "Cipher key size must be between 1 and 64 bytes.");
            }

            if (cipherNonceSize != TunnelCipherSession.NonceSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cipherNonceSize),
                    $"Cipher nonce size must be {TunnelCipherSession.NonceSize} bytes.");
            }
        }

        private static ECDiffieHellman ImportPeerP256PublicKey(ReadOnlySpan<byte> spki)
        {
            ECDiffieHellman? peer = null;
            try
            {
                peer = ECDiffieHellman.Create();
                peer.ImportSubjectPublicKeyInfo(spki, out int bytesRead);
                if (bytesRead != spki.Length)
                {
                    throw new AuthenticationException("Peer ephemeral public key contains trailing bytes.");
                }

                var parameters = peer.ExportParameters(includePrivateParameters: false);
                var oid = parameters.Curve.Oid;
                bool isP256 = peer.KeySize == 256
                    && (string.Equals(oid?.Value, P256Oid, StringComparison.Ordinal)
                        || string.Equals(oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase));

                if (!isP256)
                {
                    throw new AuthenticationException("Peer ephemeral public key does not use NIST P-256.");
                }

                var result = peer;
                peer = null;
                return result;
            }
            catch (AuthenticationException)
            {
                peer?.Dispose();
                throw;
            }
            catch (CryptographicException ex)
            {
                peer?.Dispose();
                throw new AuthenticationException("Peer ephemeral public key is invalid.", ex);
            }
        }

        private static byte[] DeriveEcdhSharedSecret(ECDiffieHellman local, ECDiffieHellman peer)
        {
            try
            {
                return local.DeriveRawSecretAgreement(peer.PublicKey);
            }
            catch (CryptographicException ex)
            {
                throw new AuthenticationException("ECDH key agreement failed.", ex);
            }
        }

        private static byte[] CombineIkm(ReadOnlySpan<byte> ecdhShared, ReadOnlySpan<byte> psk)
        {
            var ikm = new byte[ecdhShared.Length + psk.Length];
            ecdhShared.CopyTo(ikm);
            psk.CopyTo(ikm.AsSpan(ecdhShared.Length));
            return ikm;
        }

        private static void ComputeTranscriptHash(
            int sessionId,
            string normalizedCipher,
            string normalizedAuth,
            ReadOnlySpan<byte> clientNonce,
            ReadOnlySpan<byte> clientSpki,
            ZeroRttMode clientZeroRttMode,
            uint clientTicketKeyId,
            ReadOnlySpan<byte> serverNonce,
            ReadOnlySpan<byte> serverSpki,
            bool zeroRttAccepted,
            uint serverTicketKeyId,
            ReadOnlySpan<byte> serverStaticSpki,
            ReadOnlySpan<byte> channelBinding,
            Span<byte> destination)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> intBuf = stackalloc byte[4];

            AppendLengthPrefixed(hash, ProtocolLabel, intBuf);

            BinaryPrimitives.WriteInt32LittleEndian(intBuf, sessionId);
            hash.AppendData(intBuf);

            AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedCipher), intBuf);
            AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(normalizedAuth), intBuf);
            AppendLengthPrefixed(hash, clientNonce, intBuf);
            AppendLengthPrefixed(hash, clientSpki, intBuf);

            intBuf[0] = (byte)clientZeroRttMode;
            hash.AppendData(intBuf[..1]);
            BinaryPrimitives.WriteUInt32LittleEndian(intBuf, clientTicketKeyId);
            hash.AppendData(intBuf);

            AppendLengthPrefixed(hash, serverNonce, intBuf);
            AppendLengthPrefixed(hash, serverSpki, intBuf);

            intBuf[0] = zeroRttAccepted ? (byte)1 : (byte)0;
            hash.AppendData(intBuf[..1]);
            BinaryPrimitives.WriteUInt32LittleEndian(intBuf, serverTicketKeyId);
            hash.AppendData(intBuf);
            AppendLengthPrefixed(hash, serverStaticSpki, intBuf);

            AppendLengthPrefixed(hash, channelBinding, intBuf);

            hash.GetHashAndReset(destination);
        }

        private static void AppendLengthPrefixed(IncrementalHash hash, ReadOnlySpan<byte> data, Span<byte> lengthBuffer)
        {
            BinaryPrimitives.WriteInt32LittleEndian(lengthBuffer, data.Length);
            hash.AppendData(lengthBuffer);
            if (!data.IsEmpty)
            {
                hash.AppendData(data);
            }
        }

        private static TunnelSessionKeys DeriveAllKeys(
            IKeyMaterialDeriver deriver,
            ReadOnlySpan<byte> ikm,
            ReadOnlySpan<byte> transcriptHash,
            int cipherKeySize,
            int cipherNonceSize,
            Span<byte> serverAuthKey,
            Span<byte> clientAuthKey)
        {
            deriver.DeriveKey(ikm, transcriptHash, ServerAuthKeyInfo, serverAuthKey);
            deriver.DeriveKey(ikm, transcriptHash, ClientAuthKeyInfo, clientAuthKey);

            var c2sKey = new byte[cipherKeySize];
            var c2sIv = new byte[cipherNonceSize];
            var s2cKey = new byte[cipherKeySize];
            var s2cIv = new byte[cipherNonceSize];

            try
            {
                deriver.DeriveKey(ikm, transcriptHash, ClientToServerKeyInfo, c2sKey);
                deriver.DeriveKey(ikm, transcriptHash, ClientToServerIvInfo, c2sIv);
                deriver.DeriveKey(ikm, transcriptHash, ServerToClientKeyInfo, s2cKey);
                deriver.DeriveKey(ikm, transcriptHash, ServerToClientIvInfo, s2cIv);
                return new TunnelSessionKeys(c2sKey, c2sIv, s2cKey, s2cIv);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(c2sIv);
                CryptographicOperations.ZeroMemory(s2cKey);
                CryptographicOperations.ZeroMemory(s2cIv);
                throw;
            }
        }
    }
}
