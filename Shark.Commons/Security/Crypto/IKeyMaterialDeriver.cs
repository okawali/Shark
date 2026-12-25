using System;

namespace Shark.Security.Crypto
{
    /// <summary>
    /// Derives domain-separated cryptographic keys during the Shark v9 handshake.
    /// Implementations are registered as singletons and must be thread-safe.
    /// </summary>
    public interface IKeyMaterialDeriver
    {
        /// <summary>
        /// Gets the canonical name of this key deriver (for example, <c>"hkdf"</c>).
        /// </summary>
        string Name { get; }

        /// <summary>
        /// Derives key material directly into <paramref name="destination"/> from input key material,
        /// salt, and domain-separation context info.
        /// </summary>
        void DeriveKey(
            ReadOnlySpan<byte> ikm,
            ReadOnlySpan<byte> salt,
            ReadOnlySpan<byte> info,
            Span<byte> destination);
    }
}
