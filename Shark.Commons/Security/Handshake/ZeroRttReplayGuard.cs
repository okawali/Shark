using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Shark.Security.Handshake
{
    public enum ZeroRttReplayCheckResult : byte
    {
        Accepted = 0,
        ExpiredTimestamp = 1,
        ReplayDetected = 2,
        CapacityExceeded = 3
    }

    /// <summary>
    /// Thread-safe, bounded, O(1) anti-replay guard for Shark v9 0-RTT handshakes.
    /// Enforces a configurable timestamp freshness window (default <c>±30_000 ms</c>) and rejects
    /// duplicate 32-byte client nonces without allocating heap objects per lookup. Fails closed
    /// when capacity is reached instead of evicting unexpired nonces.
    /// </summary>
    public sealed class ZeroRttReplayGuard
    {
        public const long DefaultAllowedClockSkewMs = 30_000;
        public const int DefaultMaxEntries = 65_536;

        private readonly Lock _sync = new();
        private readonly Dictionary<NonceKey, long> _seen;
        private readonly Queue<(NonceKey Key, long ExpiresAtMs)> _expiryQueue;
        private readonly long _allowedSkewMs;
        private readonly int _maxEntries;
        private readonly TimeProvider _timeProvider;

        private readonly struct NonceKey : IEquatable<NonceKey>
        {
            private readonly ulong _a;
            private readonly ulong _b;
            private readonly ulong _c;
            private readonly ulong _d;

            public NonceKey(ReadOnlySpan<byte> nonce)
            {
                ref byte src = ref MemoryMarshal.GetReference(nonce);
                _a = Unsafe.ReadUnaligned<ulong>(ref src);
                _b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 8));
                _c = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 16));
                _d = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 24));
            }

            public bool Equals(NonceKey other)
                => _a == other._a && _b == other._b && _c == other._c && _d == other._d;

            public override bool Equals(object? obj) => obj is NonceKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);
        }

        public ZeroRttReplayGuard()
            : this(DefaultAllowedClockSkewMs, DefaultMaxEntries, TimeProvider.System)
        {
        }

        public ZeroRttReplayGuard(long allowedClockSkewMs, int maxEntries = DefaultMaxEntries, TimeProvider? timeProvider = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(allowedClockSkewMs);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);

            _allowedSkewMs = allowedClockSkewMs;
            _maxEntries = maxEntries;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _seen = new Dictionary<NonceKey, long>(Math.Min(maxEntries, 1024));
            _expiryQueue = new Queue<(NonceKey, long)>(Math.Min(maxEntries, 1024));
        }

        public int ActiveCount
        {
            get
            {
                lock (_sync)
                {
                    return _seen.Count;
                }
            }
        }

        public ZeroRttReplayCheckResult CheckAndRecord(ReadOnlySpan<byte> clientNonce, long clientUnixTimeMs)
        {
            if (clientNonce.Length != HandshakeCodec.NonceSize)
            {
                return ZeroRttReplayCheckResult.ReplayDetected;
            }

            long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            long skew = Math.Abs(nowMs - clientUnixTimeMs);
            if (skew > _allowedSkewMs)
            {
                return ZeroRttReplayCheckResult.ExpiredTimestamp;
            }

            var key = new NonceKey(clientNonce);
            long expiresAtMs = nowMs + (_allowedSkewMs * 2);

            lock (_sync)
            {
                EvictExpiredLocked(nowMs);

                if (_seen.ContainsKey(key))
                {
                    return ZeroRttReplayCheckResult.ReplayDetected;
                }

                // Fail closed rather than evicting unexpired nonces (prevents flood-then-replay attacks).
                if (_seen.Count >= _maxEntries)
                {
                    return ZeroRttReplayCheckResult.CapacityExceeded;
                }

                _seen.Add(key, expiresAtMs);
                _expiryQueue.Enqueue((key, expiresAtMs));
                return ZeroRttReplayCheckResult.Accepted;
            }
        }

        public bool TryAccept(ReadOnlySpan<byte> clientNonce, long clientUnixTimeMs)
            => CheckAndRecord(clientNonce, clientUnixTimeMs) == ZeroRttReplayCheckResult.Accepted;

        private void EvictExpiredLocked(long nowMs)
        {
            while (_expiryQueue.Count > 0 && _expiryQueue.Peek().ExpiresAtMs <= nowMs)
            {
                var (expiredKey, _) = _expiryQueue.Dequeue();
                _seen.Remove(expiredKey);
            }
        }
    }
}
