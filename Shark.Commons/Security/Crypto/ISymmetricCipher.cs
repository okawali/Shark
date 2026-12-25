using System;

namespace Shark.Security.Crypto
{
    /// <summary>
    /// Authenticated Encryption with Associated Data (AEAD) cipher primitive used by Shark v9.
    /// Implementations should be registered as Transient so send and receive directions own
    /// independent instances and keys.
    /// </summary>
    public interface ISymmetricCipher : IDisposable
    {
        /// <summary>
        /// Gets the canonical name of this cipher (for example, <c>"aes-256-gcm"</c> or <c>"chacha20-poly1305"</c>).
        /// </summary>
        string Name { get; }

        /// <summary>
        /// Gets the required symmetric key length in bytes.
        /// </summary>
        int KeySize { get; }

        /// <summary>
        /// Gets the required AEAD nonce length in bytes (12 bytes for AES-GCM and ChaCha20-Poly1305).
        /// </summary>
        int NonceSize { get; }

        /// <summary>
        /// Gets the authentication tag length in bytes (16 bytes for AES-GCM and ChaCha20-Poly1305).
        /// </summary>
        int TagSize { get; }

        /// <summary>
        /// Gets a value indicating whether <see cref="Initialize"/> has been called and the cipher is not disposed.
        /// </summary>
        bool IsInitialized { get; }

        /// <summary>
        /// Initializes the cipher with the supplied directional symmetric key.
        /// </summary>
        void Initialize(ReadOnlySpan<byte> key);

        /// <summary>
        /// Gets the total ciphertext + authentication tag length for a plaintext of <paramref name="plaintextLength"/> bytes.
        /// </summary>
        int GetCiphertextLength(int plaintextLength);

        /// <summary>
        /// Gets the exact plaintext length for a ciphertext + authentication tag payload of
        /// <paramref name="ciphertextAndTagLength"/> bytes, throwing <see cref="System.Security.Cryptography.CryptographicException"/>
        /// if the payload is shorter than <see cref="TagSize"/>.
        /// </summary>
        int GetPlaintextLength(int ciphertextAndTagLength);

        /// <summary>
        /// Encrypts <paramref name="plaintext"/> using <paramref name="nonce"/> and authenticates
        /// <paramref name="associatedData"/>, writing ciphertext followed by authentication tag into
        /// <paramref name="ciphertextAndTag"/>.
        /// </summary>
        /// <returns>The total number of bytes written (ciphertext + tag).</returns>
        int Encrypt(
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<byte> associatedData,
            Span<byte> ciphertextAndTag);

        /// <summary>
        /// Decrypts and authenticates <paramref name="ciphertextAndTag"/> using <paramref name="nonce"/>
        /// and <paramref name="associatedData"/>, writing plaintext into <paramref name="plaintext"/>.
        /// </summary>
        /// <returns>The number of plaintext bytes written.</returns>
        int Decrypt(
            ReadOnlySpan<byte> ciphertextAndTag,
            ReadOnlySpan<byte> nonce,
            ReadOnlySpan<byte> associatedData,
            Span<byte> plaintext);
    }
}
