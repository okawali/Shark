using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;

namespace Shark.Security.Handshake
{
    /// <summary>
    /// Thread-safe server-side rotating semi-static NIST P-256 ECDH key manager enabling 0-RTT
    /// handshakes even when <c>auth: none</c> is configured (and hybrid ECDH+PSK 0-RTT under <c>SimpleAuth</c>).
    /// Keeps current + previous keypair across rotations for zero-disruption rollovers.
    /// </summary>
    public sealed class ServerZeroRttTicketManager : IDisposable
    {
        public static readonly TimeSpan DefaultRotationInterval = TimeSpan.FromHours(1);

        private readonly Lock _sync = new();
        private readonly TimeSpan _rotationInterval;
        private readonly TimeProvider _timeProvider;

        private TicketKeyEntry _current;
        private TicketKeyEntry? _previous;
        private bool _disposed;

        private sealed class TicketKeyEntry(uint keyId, ECDiffieHellman key, byte[] spki, DateTimeOffset createdUtc)
        {
            public uint KeyId { get; } = keyId;
            public ECDiffieHellman Key { get; } = key;
            public byte[] Spki { get; } = spki;
            public DateTimeOffset CreatedUtc { get; } = createdUtc;
        }

        public ServerZeroRttTicketManager()
            : this(DefaultRotationInterval, TimeProvider.System)
        {
        }

        public ServerZeroRttTicketManager(TimeSpan rotationInterval, TimeProvider? timeProvider = null)
        {
            if (rotationInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(rotationInterval));
            }

            _rotationInterval = rotationInterval;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _current = CreateNewEntry(_timeProvider.GetUtcNow());
        }

        public (uint KeyId, byte[] PublicKeySpki) GetCurrentPublicKey()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RotateIfNeededLocked();
                return (_current.KeyId, _current.Spki);
            }
        }

        public void RotateNow()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RotateLocked(_timeProvider.GetUtcNow());
            }
        }

        public bool TryDeriveSharedSecret(uint keyId, ECDiffieHellman clientEphemeral, out byte[] sharedSecret)
        {
            ArgumentNullException.ThrowIfNull(clientEphemeral);
            sharedSecret = [];

            if (keyId == 0)
            {
                return false;
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RotateIfNeededLocked();

                TicketKeyEntry? entry = _current.KeyId == keyId
                    ? _current
                    : (_previous?.KeyId == keyId ? _previous : null);

                if (entry is null)
                {
                    return false;
                }

                try
                {
                    sharedSecret = entry.Key.DeriveRawSecretAgreement(clientEphemeral.PublicKey);
                    return true;
                }
                catch (CryptographicException)
                {
                    return false;
                }
            }
        }

        private void RotateIfNeededLocked()
        {
            var now = _timeProvider.GetUtcNow();
            if (now - _current.CreatedUtc >= _rotationInterval)
            {
                RotateLocked(now);
            }
        }

        private void RotateLocked(DateTimeOffset now)
        {
            _previous?.Key.Dispose();
            _previous = _current;
            _current = CreateNewEntry(now, _previous.KeyId);
        }

        private static TicketKeyEntry CreateNewEntry(DateTimeOffset createdUtc, uint avoidKeyId = 0)
        {
            uint keyId;
            do
            {
                keyId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
            }
            while (keyId == 0 || keyId == avoidKeyId);

            var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var spki = ecdh.ExportSubjectPublicKeyInfo();
            return new TicketKeyEntry(keyId, ecdh, spki, createdUtc);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _current.Key.Dispose();
                _previous?.Key.Dispose();
                _previous = null;
            }
        }
    }

    /// <summary>
    /// Thread-safe client-side bounded cache of server 0-RTT semi-static public keys learned from <c>SERVER_HELLO</c>.
    /// </summary>
    public sealed class ClientZeroRttSessionCache
    {
        public const int DefaultMaxEntries = 1_024;
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(2);

        private readonly ConcurrentDictionary<string, CachedTicket> _tickets = new(StringComparer.OrdinalIgnoreCase);
        private readonly TimeProvider _timeProvider;
        private readonly int _maxEntries;

        private sealed record CachedTicket(uint KeyId, byte[] ServerStaticSpki, DateTimeOffset ExpiresUtc);

        public ClientZeroRttSessionCache()
            : this(DefaultMaxEntries, TimeProvider.System)
        {
        }

        public ClientZeroRttSessionCache(int maxEntries, TimeProvider? timeProvider = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
            _maxEntries = maxEntries;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public bool TryGet(string serverKey, out uint keyId, out byte[] serverStaticSpki)
        {
            keyId = 0;
            serverStaticSpki = [];

            if (string.IsNullOrWhiteSpace(serverKey))
            {
                return false;
            }

            if (!_tickets.TryGetValue(serverKey, out var entry))
            {
                return false;
            }

            if (_timeProvider.GetUtcNow() >= entry.ExpiresUtc)
            {
                _tickets.TryRemove(serverKey, out _);
                return false;
            }

            keyId = entry.KeyId;
            serverStaticSpki = entry.ServerStaticSpki;
            return true;
        }

        public void Store(string serverKey, uint keyId, ReadOnlySpan<byte> serverStaticSpki, TimeSpan? ttl = null)
        {
            if (string.IsNullOrWhiteSpace(serverKey) || keyId == 0 || serverStaticSpki.IsEmpty)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            if (_tickets.Count >= _maxEntries && !_tickets.ContainsKey(serverKey))
            {
                foreach (var kv in _tickets)
                {
                    if (now >= kv.Value.ExpiresUtc)
                    {
                        _tickets.TryRemove(kv.Key, out _);
                    }
                }

                if (_tickets.Count >= _maxEntries)
                {
                    _tickets.Clear();
                }
            }

            _tickets[serverKey] = new CachedTicket(keyId, serverStaticSpki.ToArray(), now + (ttl ?? DefaultTtl));
        }

        public void Invalidate(string serverKey)
        {
            if (!string.IsNullOrWhiteSpace(serverKey))
            {
                _tickets.TryRemove(serverKey, out _);
            }
        }
    }
}
