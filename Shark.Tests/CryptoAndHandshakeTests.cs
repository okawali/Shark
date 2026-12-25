using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.Constants;
using Shark.Data;
using Shark.DependencyInjection.Extensions;
using Shark.Net;
using Shark.Plugins;
using Shark.Plugins.Internal;
using Shark.Security;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Security.Handshake;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class CryptoAndHandshakeTests
    {
        [Theory]
        [InlineData("aes-256-gcm")]
        [InlineData("chacha20-poly1305")]
        public void SymmetricCipher_UninitializedAndTamperAndOverlapChecks(string cipherName)
        {
            using var cipher = CreateCipher(cipherName);
            Assert.False(cipher.IsInitialized);

            Assert.Throws<InvalidOperationException>(() => cipher.Encrypt(new byte[4], new byte[12], default, new byte[20]));
            Assert.Throws<InvalidOperationException>(() => cipher.Decrypt(new byte[20], new byte[12], default, new byte[4]));

            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] aad = Encoding.UTF8.GetBytes("header-aad");
            byte[] plain = RandomNumberGenerator.GetBytes(4096);
            byte[] ct = new byte[cipher.GetCiphertextLength(plain.Length)];
            byte[] decrypted = new byte[plain.Length];

            cipher.Initialize(key);
            Assert.True(cipher.IsInitialized);
            Assert.Equal(plain.Length + 16, cipher.Encrypt(plain, nonce, aad, ct));
            Assert.Equal(plain.Length, cipher.Decrypt(ct, nonce, aad, decrypted));
            Assert.Equal(plain, decrypted);

            // Overlap check
            byte[] shared = new byte[64];
            Assert.Throws<ArgumentException>(() => cipher.Encrypt(shared.AsSpan(0, 16), nonce, aad, shared.AsSpan(0, 32)));

            // Tag tamper
            ct[^1] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(ct, nonce, aad, decrypted));
        }

        [Theory]
        [InlineData("aes-256-gcm")]
        [InlineData("chacha20-poly1305")]
        public async Task TunnelCipherSession_AndSharkFrameIO_EnforceAadDirectionOrderAndCleanEof(string cipherName)
        {
            byte[] c2sKey = RandomNumberGenerator.GetBytes(32);
            byte[] c2sIv = RandomNumberGenerator.GetBytes(12);
            byte[] s2cKey = RandomNumberGenerator.GetBytes(32);
            byte[] s2cIv = RandomNumberGenerator.GetBytes(12);

            using var clientSession = new TunnelCipherSession(CreateCipher(cipherName), CreateCipher(cipherName), c2sKey, c2sIv, s2cKey, s2cIv);
            using var serverSession = new TunnelCipherSession(CreateCipher(cipherName), CreateCipher(cipherName), s2cKey, s2cIv, c2sKey, c2sIv);
            using var writeLock = new SemaphoreSlim(1, 1);

            var (cStream, sStream) = DuplexStream.CreatePair();

            // Empty frame (HALF_CLOSE)
            await SharkFrameIO.WriteEncryptedBlockAsync(cStream, clientSession, new BlockData { Type = BlockType.HALF_CLOSE, Id = 5 }, writeLock);
            var rxEmpty = await SharkFrameIO.ReadEncryptedBlockAsync(sStream, serverSession);
            Assert.NotNull(rxEmpty);
            Assert.Equal(BlockType.HALF_CLOSE, rxEmpty.Value.Type);
            Assert.Equal(5, rxEmpty.Value.Id);
            Assert.Equal(0, rxEmpty.Value.Data.Length);

            // 64 KB frame
            byte[] payload = RandomNumberGenerator.GetBytes(65_536);
            await SharkFrameIO.WriteEncryptedBlockAsync(cStream, clientSession, new BlockData { Type = BlockType.DATA, Id = 5, BlockNumber = 1, Data = payload }, writeLock);
            var rxBig = await SharkFrameIO.ReadEncryptedBlockAsync(sStream, serverSession);
            Assert.NotNull(rxBig);
            Assert.True(rxBig.Value.Data.Span.SequenceEqual(payload));

            // AAD header tamper (flip stream Id, Type, BlockNumber)
            byte[] wire = new byte[clientSession.GetEncryptedFrameLength(16)];
            clientSession.EncryptFrame(new BlockData { Type = BlockType.DATA, Id = 7, BlockNumber = 2 }, new byte[16], wire);
            byte[] tamperedId = (byte[])wire.Clone();
            tamperedId[4] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => serverSession.DecryptPayload(tamperedId.AsSpan(0, 24), tamperedId.AsSpan(24), new byte[16]));

            byte[] tamperedType = (byte[])wire.Clone();
            tamperedType[3] = BlockType.DISCONNECT;
            Assert.ThrowsAny<CryptographicException>(() => serverSession.DecryptPayload(tamperedType.AsSpan(0, 24), tamperedType.AsSpan(24), new byte[16]));

            // Reflection attack (C->S frame decrypted by client receive direction)
            Assert.ThrowsAny<CryptographicException>(() => clientSession.DecryptPayload(wire.AsSpan(0, 24), wire.AsSpan(24), new byte[16]));

            // Out-of-order / replay: decrypt valid frame once, then replay same bytes -> must fail because counter advanced!
            Assert.Equal(16, serverSession.DecryptPayload(wire.AsSpan(0, 24), wire.AsSpan(24), new byte[16]));
            Assert.ThrowsAny<CryptographicException>(() => serverSession.DecryptPayload(wire.AsSpan(0, 24), wire.AsSpan(24), new byte[16]));

            // Clean EOF at frame boundary returns null
            cStream.CompleteWrite();
            Assert.Null(await SharkFrameIO.ReadEncryptedBlockAsync(sStream, serverSession));
        }

        [Theory]
        [InlineData("hkdf", "aes-256-gcm", "none")]
        [InlineData("scrypt", "chacha20-poly1305", "simple")]
        public async Task SharkHandshake_1RttMutualAuth_AndNegativeSecurityCases(string keygenName, string cipherName, string authName)
        {
            using var sp = BuildPluginServiceProvider("alice", "secret-pass");
            var deriver = sp.GetByName<IKeyMaterialDeriver>(keygenName);
            var auth = sp.GetByName<IAuthenticator>(authName);
            using var cert = TlsCertificateUtils.CreateEphemeralSelfSignedCertificate();
            byte[] certHash = TlsCertificateUtils.GetCertificateSha256(cert);

            // Happy path 1-RTT
            var (c, s) = DuplexStream.CreatePair();
            var ct = SharkHandshake.ExecuteClientAsync(c, 100, auth, deriver, cipherName, channelBinding: certHash);
            var st = SharkHandshake.ExecuteServerAsync(s, 200, auth, deriver, cipherName, channelBinding: certHash);
            await Task.WhenAll(ct, st);

            using var cRes = await ct;
            using var sRes = await st;
            Assert.Equal(100, cRes.SessionId);
            Assert.Equal(100, sRes.SessionId);
            Assert.True(cRes.Keys.ClientToServerKey.SequenceEqual(sRes.Keys.ClientToServerKey));
            Assert.True(cRes.Keys.ServerToClientKey.SequenceEqual(sRes.Keys.ServerToClientKey));
            Assert.False(cRes.Keys.ClientToServerKey.SequenceEqual(cRes.Keys.ServerToClientKey));

            // MITM mismatched channelBinding fails client authentication
            var (c2, s2) = DuplexStream.CreatePair();
            var ct2 = SharkHandshake.ExecuteClientAsync(c2, 100, auth, deriver, cipherName, channelBinding: RandomNumberGenerator.GetBytes(32));
            var st2 = SharkHandshake.ExecuteServerAsync(s2, 200, auth, deriver, cipherName, channelBinding: certHash);
            await Assert.ThrowsAsync<AuthenticationException>(() => ct2);
            c2.CompleteWrite();
            await Assert.ThrowsAsync<AuthenticationException>(() => st2);

            // Cipher mismatch fails server
            var (c3, s3) = DuplexStream.CreatePair();
            var otherCipher = cipherName == "aes-256-gcm" ? "chacha20-poly1305" : "aes-256-gcm";
            var st3 = SharkHandshake.ExecuteServerAsync(s3, 200, auth, deriver, otherCipher);
            var ct3 = SharkHandshake.ExecuteClientAsync(c3, 100, auth, deriver, cipherName);
            await Assert.ThrowsAsync<AuthenticationException>(() => st3);
            s3.CompleteWrite();
            await Assert.ThrowsAsync<AuthenticationException>(() => ct3);
        }

        [Fact]
        public async Task SharkHandshake_SimpleAuthWrongPasswordAndMissingConfigFailClosed()
        {
            // Missing simpleAuth config throws InvalidOperationException on resolution
            using var missingSp = BuildPluginServiceProvider(null, null);
            Assert.Throws<InvalidOperationException>(() => missingSp.GetByName<IAuthenticator>("simple"));

            using var goodSp = BuildPluginServiceProvider("alice", "good-password");
            using var badSp = BuildPluginServiceProvider("alice", "wrong-password");
            var hkdf = goodSp.GetByName<IKeyMaterialDeriver>("hkdf");

            var (c, s) = DuplexStream.CreatePair();
            var ct = SharkHandshake.ExecuteClientAsync(c, 1, badSp.GetByName<IAuthenticator>("simple"), hkdf, "aes-256-gcm");
            var st = SharkHandshake.ExecuteServerAsync(s, 2, goodSp.GetByName<IAuthenticator>("simple"), hkdf, "aes-256-gcm");
            await Assert.ThrowsAsync<AuthenticationException>(() => ct);
            c.CompleteWrite();
            await Assert.ThrowsAsync<AuthenticationException>(() => st);
        }

        [Fact]
        public async Task SharkHandshake_ZeroRtt_PskColdStart_ReplayRejection_TicketAndRotationFallback()
        {
            using var sp = BuildPluginServiceProvider("alice", "zero-rtt-password");
            var simpleAuth = sp.GetByName<IAuthenticator>("simple");
            var noneAuth = sp.GetByName<IAuthenticator>("none");
            var hkdf = sp.GetByName<IKeyMaterialDeriver>("hkdf");
            Func<ISymmetricCipher> cipherFactory = () => sp.GetByName<ISymmetricCipher>("aes-256-gcm");

            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            using var ticketMgr = new ServerZeroRttTicketManager(TimeSpan.FromHours(1), clock);
            var replayGuard = new ZeroRttReplayGuard(30_000, 1024, clock);
            var clientCache = new ClientZeroRttSessionCache(64, clock);

            // 1. Cold-start PSK 0-RTT succeeds and delivers EarlyData on 1st connection!
            var earlyConnect = ZeroRttConnectPayload.Encode(42, new HostData { Address = "example.com", Port = 443, Type = RemoteType.Tcp });
            {
                var (c, s) = DuplexStream.CreatePair();
                var ct = SharkHandshake.ExecuteClientAsync(c, 10, simpleAuth, hkdf, "aes-256-gcm",
                    enableZeroRtt: true, earlyData: earlyConnect, cipherFactory: cipherFactory, timeProvider: clock);
                var st = SharkHandshake.ExecuteServerAsync(s, 20, simpleAuth, hkdf, "aes-256-gcm",
                    cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard);
                await Task.WhenAll(ct, st);
                using var cr = await ct;
                using var sr = await st;
                Assert.True(cr.ZeroRttAccepted);
                Assert.True(sr.ZeroRttAccepted);
                Assert.True(ZeroRttConnectPayload.TryDecode(sr.EarlyData.Span, out int streamId, out var host));
                Assert.Equal(42, streamId);
                Assert.Equal("example.com", host!.Address);
            }

            // 2. Wire replay of captured 0-RTT CLIENT_HELLO MUST fail with AuthenticationException!
            {
                var captureClient = new System.IO.MemoryStream();
                using var pending = await SharkHandshake.BeginClientZeroRttAsync(captureClient, 11, simpleAuth, hkdf, "aes-256-gcm",
                    enableZeroRtt: true, earlyData: earlyConnect, cipherFactory: cipherFactory, timeProvider: clock);
                byte[] capturedClientHello = captureClient.ToArray();

                // First submission accepted
                var (c1, s1) = DuplexStream.CreatePair();
                await c1.WriteAsync(capturedClientHello);
                var s1Task = SharkHandshake.ExecuteServerAsync(s1, 21, simpleAuth, hkdf, "aes-256-gcm",
                    cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard);
                using var sr1 = await s1Task;
                Assert.True(sr1.ZeroRttAccepted);

                // Exact replay rejected!
                var (c2, s2) = DuplexStream.CreatePair();
                await c2.WriteAsync(capturedClientHello);
                await Assert.ThrowsAsync<AuthenticationException>(() =>
                    SharkHandshake.ExecuteServerAsync(s2, 22, simpleAuth, hkdf, "aes-256-gcm",
                        cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard));

                // Stale timestamp outside ±30s window rejected!
                clock.Advance(TimeSpan.FromSeconds(45));
                var (c3, s3) = DuplexStream.CreatePair();
                await c3.WriteAsync(capturedClientHello);
                await Assert.ThrowsAsync<AuthenticationException>(() =>
                    SharkHandshake.ExecuteServerAsync(s3, 23, simpleAuth, hkdf, "aes-256-gcm",
                        cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard));
            }

            // 3. Ticket-based 0-RTT under auth: none (1st connection learns ticket, 2nd uses 0-RTT, rotated ticket falls back gracefully to 1-RTT)
            const string cacheKey = "tcp://127.0.0.1:12306";
            {
                var (c, s) = DuplexStream.CreatePair();
                var ct = SharkHandshake.ExecuteClientAsync(c, 30, noneAuth, hkdf, "aes-256-gcm",
                    enableZeroRtt: true, cipherFactory: cipherFactory, zeroRttCache: clientCache, serverCacheKey: cacheKey, timeProvider: clock);
                var st = SharkHandshake.ExecuteServerAsync(s, 40, noneAuth, hkdf, "aes-256-gcm",
                    cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard);
                await Task.WhenAll(ct, st);
                using var cr = await ct;
                using var sr = await st;
                Assert.False(cr.ZeroRttAccepted);
                Assert.True(SharkHandshake.CanAttemptZeroRtt(noneAuth, clientCache, cacheKey));
            }

            {
                var (c, s) = DuplexStream.CreatePair();
                var ct = SharkHandshake.ExecuteClientAsync(c, 31, noneAuth, hkdf, "aes-256-gcm",
                    enableZeroRtt: true, earlyData: earlyConnect, cipherFactory: cipherFactory, zeroRttCache: clientCache, serverCacheKey: cacheKey, timeProvider: clock);
                var st = SharkHandshake.ExecuteServerAsync(s, 41, noneAuth, hkdf, "aes-256-gcm",
                    cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard);
                await Task.WhenAll(ct, st);
                using var cr = await ct;
                using var sr = await st;
                Assert.True(cr.ZeroRttAccepted);
                Assert.True(sr.ZeroRttAccepted);
            }

            // Rotate tickets twice -> evicts cached KeyId -> graceful 1-RTT fallback with zero error!
            ticketMgr.RotateNow();
            ticketMgr.RotateNow();
            {
                var (c, s) = DuplexStream.CreatePair();
                var ct = SharkHandshake.ExecuteClientAsync(c, 32, noneAuth, hkdf, "aes-256-gcm",
                    enableZeroRtt: true, earlyData: earlyConnect, cipherFactory: cipherFactory, zeroRttCache: clientCache, serverCacheKey: cacheKey, timeProvider: clock);
                var st = SharkHandshake.ExecuteServerAsync(s, 42, noneAuth, hkdf, "aes-256-gcm",
                    cipherFactory: cipherFactory, ticketManager: ticketMgr, replayGuard: replayGuard);
                await Task.WhenAll(ct, st);
                using var cr = await ct;
                using var sr = await st;
                Assert.False(cr.ZeroRttAccepted);
                Assert.False(sr.ZeroRttAccepted);
            }
        }

        private static ISymmetricCipher CreateCipher(string name) => name switch
        {
            "aes-256-gcm" => new AesGcmCipher(),
            "chacha20-poly1305" => new ChaCha20Poly1305Cipher(),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        private static ServiceProvider BuildPluginServiceProvider(string? user, string? password)
        {
            var dict = new Dictionary<string, string?>
            {
                ["pluginRoot"] = TestPaths.PluginsDirectory
            };
            if (user is not null) dict["simpleAuth:user"] = user;
            if (password is not null) dict["simpleAuth:password"] = password;

            var cfg = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(cfg);
            new PluginLoader("${pluginRoot}").Load(services, cfg);
            return services.BuildServiceProvider();
        }
    }
}
