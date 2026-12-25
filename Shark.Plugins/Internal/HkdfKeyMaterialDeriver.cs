using Shark.Security.Crypto;
using System;
using System.Security.Cryptography;

namespace Shark.Plugins.Internal
{
    public sealed class HkdfKeyMaterialDeriver : IKeyMaterialDeriver
    {
        public string Name => "hkdf";

        public void DeriveKey(
            ReadOnlySpan<byte> ikm,
            ReadOnlySpan<byte> salt,
            ReadOnlySpan<byte> info,
            Span<byte> destination)
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, destination, salt, info);
        }
    }
}
