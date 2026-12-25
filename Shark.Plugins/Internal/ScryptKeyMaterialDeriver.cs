using Norgerman.Cryptography.Scrypt;
using Shark.Security.Crypto;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Shark.Plugins.Internal
{
    /// <summary>
    /// RFC 7914 Scrypt <see cref="IKeyMaterialDeriver"/> (<c>"scrypt"</c>, N=1024, r=8, p=1)
    /// backed by <c>Norgerman.Cryptography.Scrypt</c> with domain-separated <c>salt + info</c> framing.
    /// </summary>
    [SkipLocalsInit]
    public sealed class ScryptKeyMaterialDeriver : IKeyMaterialDeriver
    {
        public const int DefaultCostN = 1024;
        public const int DefaultBlockSizeR = 8;
        public const int DefaultParallelismP = 1;

        public string Name => "scrypt";

        public void DeriveKey(
            ReadOnlySpan<byte> ikm,
            ReadOnlySpan<byte> salt,
            ReadOnlySpan<byte> info,
            Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            int combinedLen = checked(8 + salt.Length + info.Length);
            byte[] rentedSalt = ArrayPool<byte>.Shared.Rent(combinedLen);
            byte[]? derived = null;
            try
            {
                var combinedSalt = rentedSalt.AsSpan(0, combinedLen);
                BinaryPrimitives.WriteInt32LittleEndian(combinedSalt[0..4], salt.Length);
                salt.CopyTo(combinedSalt.Slice(4, salt.Length));
                BinaryPrimitives.WriteInt32LittleEndian(combinedSalt.Slice(4 + salt.Length, 4), info.Length);
                info.CopyTo(combinedSalt.Slice(8 + salt.Length, info.Length));

                derived = ScryptUtil.Scrypt(
                    ikm,
                    combinedSalt,
                    DefaultCostN,
                    DefaultBlockSizeR,
                    DefaultParallelismP,
                    destination.Length);

                derived.CopyTo(destination);
            }
            finally
            {
                if (derived is not null)
                {
                    CryptographicOperations.ZeroMemory(derived);
                }

                CryptographicOperations.ZeroMemory(rentedSalt.AsSpan(0, combinedLen));
                ArrayPool<byte>.Shared.Return(rentedSalt);
            }
        }
    }
}
