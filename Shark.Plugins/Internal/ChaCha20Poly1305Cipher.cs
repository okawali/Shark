using Shark.Security.Crypto;
using System;
using System.Security.Cryptography;

namespace Shark.Plugins.Internal
{
    public sealed class ChaCha20Poly1305Cipher : ISymmetricCipher
    {
        public const int RequiredKeySize = 32;
        public const int RequiredNonceSize = 12;
        public const int AuthenticationTagSize = 16;

        private ChaCha20Poly1305? _cipher;
        private bool _disposed;

        public string Name => "chacha20-poly1305";
        public int KeySize => RequiredKeySize;
        public int NonceSize => RequiredNonceSize;
        public int TagSize => AuthenticationTagSize;
        public bool IsInitialized => !_disposed && _cipher is not null;

        public void Initialize(ReadOnlySpan<byte> key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (key.Length != RequiredKeySize)
            {
                throw new ArgumentException($"ChaCha20-Poly1305 requires a {RequiredKeySize}-byte key.", nameof(key));
            }

            _cipher?.Dispose();
            _cipher = new ChaCha20Poly1305(key);
        }

        public int GetCiphertextLength(int plaintextLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
            return checked(plaintextLength + AuthenticationTagSize);
        }

        public int GetPlaintextLength(int ciphertextAndTagLength)
        {
            if (ciphertextAndTagLength < AuthenticationTagSize)
            {
                throw new CryptographicException("The ChaCha20-Poly1305 payload is shorter than the authentication tag.");
            }

            return ciphertextAndTagLength - AuthenticationTagSize;
        }

        public int Encrypt(
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<byte> associatedData,
            Span<byte> ciphertextAndTag)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var cipher = _cipher ?? throw new InvalidOperationException("ChaCha20Poly1305Cipher must be initialized before calling Encrypt.");

            if (nonce.Length != RequiredNonceSize)
            {
                throw new ArgumentException($"ChaCha20-Poly1305 requires a {RequiredNonceSize}-byte nonce.", nameof(nonce));
            }

            int totalLength = GetCiphertextLength(plaintext.Length);
            if (ciphertextAndTag.Length < totalLength)
            {
                throw new ArgumentException("The destination buffer is too small for the encrypted payload and tag.", nameof(ciphertextAndTag));
            }

            if (plaintext.Overlaps(ciphertextAndTag))
            {
                throw new ArgumentException("The plaintext and destination buffers must not overlap.", nameof(ciphertextAndTag));
            }

            var ciphertext = ciphertextAndTag[..plaintext.Length];
            var tag = ciphertextAndTag.Slice(plaintext.Length, AuthenticationTagSize);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            return totalLength;
        }

        public int Decrypt(
            ReadOnlySpan<byte> ciphertextAndTag,
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<byte> associatedData,
            Span<byte> plaintext)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var cipher = _cipher ?? throw new InvalidOperationException("ChaCha20Poly1305Cipher must be initialized before calling Decrypt.");

            if (nonce.Length != RequiredNonceSize)
            {
                throw new ArgumentException($"ChaCha20-Poly1305 requires a {RequiredNonceSize}-byte nonce.", nameof(nonce));
            }

            int plaintextLength = GetPlaintextLength(ciphertextAndTag.Length);
            if (plaintext.Length < plaintextLength)
            {
                throw new ArgumentException("The destination buffer is too small for the decrypted plaintext.", nameof(plaintext));
            }

            if (ciphertextAndTag.Overlaps(plaintext))
            {
                throw new ArgumentException("The ciphertext and destination buffers must not overlap.", nameof(plaintext));
            }

            var ciphertext = ciphertextAndTag[..plaintextLength];
            var tag = ciphertextAndTag.Slice(plaintextLength, AuthenticationTagSize);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext[..plaintextLength], associatedData);
            return plaintextLength;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cipher?.Dispose();
            _cipher = null;
        }
    }
}
