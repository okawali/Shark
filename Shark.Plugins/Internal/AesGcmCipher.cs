using Shark.Security.Crypto;
using System;
using System.Security.Cryptography;

namespace Shark.Plugins.Internal
{
    public sealed class AesGcmCipher : ISymmetricCipher
    {
        public const int RequiredKeySize = 32;
        public const int RequiredNonceSize = 12;
        public const int AuthenticationTagSize = 16;

        private AesGcm? _gcm;
        private bool _disposed;

        public string Name => "aes-256-gcm";
        public int KeySize => RequiredKeySize;
        public int NonceSize => RequiredNonceSize;
        public int TagSize => AuthenticationTagSize;
        public bool IsInitialized => !_disposed && _gcm is not null;

        public void Initialize(ReadOnlySpan<byte> key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (key.Length != RequiredKeySize)
            {
                throw new ArgumentException($"AES-256-GCM requires a {RequiredKeySize}-byte key.", nameof(key));
            }

            _gcm?.Dispose();
            _gcm = new AesGcm(key, AuthenticationTagSize);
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
                throw new CryptographicException("The AES-GCM payload is shorter than the authentication tag.");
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

            var gcm = _gcm ?? throw new InvalidOperationException("AesGcmCipher must be initialized before calling Encrypt.");

            if (nonce.Length != RequiredNonceSize)
            {
                throw new ArgumentException($"AES-256-GCM requires a {RequiredNonceSize}-byte nonce.", nameof(nonce));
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
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            return totalLength;
        }

        public int Decrypt(
            ReadOnlySpan<byte> ciphertextAndTag,
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<byte> associatedData,
            Span<byte> plaintext)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var gcm = _gcm ?? throw new InvalidOperationException("AesGcmCipher must be initialized before calling Decrypt.");

            if (nonce.Length != RequiredNonceSize)
            {
                throw new ArgumentException($"AES-256-GCM requires a {RequiredNonceSize}-byte nonce.", nameof(nonce));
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
            gcm.Decrypt(nonce, ciphertext, tag, plaintext[..plaintextLength], associatedData);
            return plaintextLength;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gcm?.Dispose();
            _gcm = null;
        }
    }
}
