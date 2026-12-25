using Shark.Constants;
using Shark.Data;
using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace Shark.Security.Crypto
{
    /// <summary>
    /// Stateful directional AEAD session for a Shark v9 tunnel connection.
    /// Holds two independent <see cref="ISymmetricCipher"/> instances with distinct directional keys,
    /// base IVs, and strictly monotonic 64-bit frame counters (TLS 1.3-style <c>baseIv XOR LE64(counter)</c>,
    /// zero nonce bytes on the wire), authenticating the exact 24-byte <see cref="BlockData"/> wire header as AAD.
    /// Send and receive paths use independent locks so uplink and downlink never contend.
    /// </summary>
    [SkipLocalsInit]
    public sealed class TunnelCipherSession : IDisposable
    {
        public const int NonceSize = 12;
        public const ulong MaxFrameCount = 1UL << 48;

        private readonly Lock _sendSync = new();
        private readonly Lock _receiveSync = new();
        private readonly ISymmetricCipher _sendCipher;
        private readonly ISymmetricCipher _receiveCipher;
        private readonly byte[] _sendBaseIv;
        private readonly byte[] _receiveBaseIv;

        private ulong _sendCounter;
        private ulong _receiveCounter;
        private bool _disposed;

        public string CipherName => _sendCipher.Name;
        public int TagSize => _sendCipher.TagSize;

        public ulong SendCounter
        {
            get
            {
                lock (_sendSync)
                {
                    return _sendCounter;
                }
            }
        }

        public ulong ReceiveCounter
        {
            get
            {
                lock (_receiveSync)
                {
                    return _receiveCounter;
                }
            }
        }

        public TunnelCipherSession(
            ISymmetricCipher sendCipher,
            ISymmetricCipher receiveCipher,
            ReadOnlySpan<byte> sendKey,
            ReadOnlySpan<byte> sendBaseIv,
            ReadOnlySpan<byte> receiveKey,
            ReadOnlySpan<byte> receiveBaseIv)
        {
            ArgumentNullException.ThrowIfNull(sendCipher);
            ArgumentNullException.ThrowIfNull(receiveCipher);

            if (ReferenceEquals(sendCipher, receiveCipher))
            {
                throw new ArgumentException("Send and receive cipher instances must be distinct.", nameof(receiveCipher));
            }

            if (sendCipher.NonceSize != NonceSize || receiveCipher.NonceSize != NonceSize)
            {
                throw new ArgumentException($"TunnelCipherSession requires {NonceSize}-byte AEAD nonces.");
            }

            if (sendKey.Length != sendCipher.KeySize)
            {
                throw new ArgumentException($"Send key must be {sendCipher.KeySize} bytes.", nameof(sendKey));
            }

            if (receiveKey.Length != receiveCipher.KeySize)
            {
                throw new ArgumentException($"Receive key must be {receiveCipher.KeySize} bytes.", nameof(receiveKey));
            }

            if (sendBaseIv.Length != NonceSize)
            {
                throw new ArgumentException($"Send base IV must be {NonceSize} bytes.", nameof(sendBaseIv));
            }

            if (receiveBaseIv.Length != NonceSize)
            {
                throw new ArgumentException($"Receive base IV must be {NonceSize} bytes.", nameof(receiveBaseIv));
            }

            _sendCipher = sendCipher;
            _receiveCipher = receiveCipher;
            _sendBaseIv = sendBaseIv.ToArray();
            _receiveBaseIv = receiveBaseIv.ToArray();

            try
            {
                _sendCipher.Initialize(sendKey);
                _receiveCipher.Initialize(receiveKey);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(_sendBaseIv);
                CryptographicOperations.ZeroMemory(_receiveBaseIv);
                throw;
            }
        }

        public int GetCiphertextLength(int plaintextLength) => _sendCipher.GetCiphertextLength(plaintextLength);

        public int GetPlaintextLength(int ciphertextAndTagLength) => _receiveCipher.GetPlaintextLength(ciphertextAndTagLength);

        public int GetEncryptedFrameLength(int plaintextLength) => checked(BlockData.HEADER_SIZE + _sendCipher.GetCiphertextLength(plaintextLength));

        /// <summary>
        /// Computes a 12-byte TLS 1.3-style deterministic nonce:
        /// <c>destination[0..4] = baseIv[0..4]</c>,
        /// <c>destination[4..12] = baseIv[4..12] XOR LE64(counter)</c>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeNonce(ReadOnlySpan<byte> baseIv, ulong counter, Span<byte> destination)
        {
            if ((uint)baseIv.Length < NonceSize)
            {
                throw new ArgumentException($"Base IV must be at least {NonceSize} bytes.", nameof(baseIv));
            }

            if ((uint)destination.Length < NonceSize)
            {
                throw new ArgumentException($"Nonce destination must be at least {NonceSize} bytes.", nameof(destination));
            }

            ref byte src = ref MemoryMarshal.GetReference(baseIv);
            ref byte dst = ref MemoryMarshal.GetReference(destination);

            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<uint>(ref src));
            ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 4));
            ulong counterLe = BitConverter.IsLittleEndian ? counter : BinaryPrimitives.ReverseEndianness(counter);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), tail ^ counterLe);
        }

        /// <summary>
        /// Writes a complete authenticated frame (<c>[24B canonical header | ciphertext + tag]</c>) into
        /// <paramref name="destination"/>, authenticating the 24-byte wire header as AAD.
        /// Callers writing to a shared stream MUST invoke this while holding the stream write lock so
        /// strictly monotonic send nonces match exact wire transmission order.
        /// </summary>
        public int EncryptFrame(in BlockData headerTemplate, ReadOnlySpan<byte> plaintext, Span<byte> destination)
        {
            if (headerTemplate.Type == BlockType.INVALID)
            {
                throw new ArgumentException("Cannot encrypt a block with BlockType.INVALID.", nameof(headerTemplate));
            }

            int ciphertextLength = _sendCipher.GetCiphertextLength(plaintext.Length);
            if (ciphertextLength > SharkDefaults.MaximumBlockLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(plaintext),
                    ciphertextLength,
                    $"Encrypted payload length ({ciphertextLength}) exceeds MaximumBlockLength ({SharkDefaults.MaximumBlockLength}).");
            }

            int totalLength = BlockData.HEADER_SIZE + ciphertextLength;
            if (destination.Length < totalLength)
            {
                throw new ArgumentException(
                    $"Destination buffer ({destination.Length} bytes) is smaller than required frame size ({totalLength} bytes).",
                    nameof(destination));
            }

            lock (_sendSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_sendCounter >= MaxFrameCount)
                {
                    throw new CryptographicException("Send nonce counter exhausted; tunnel must be re-established.");
                }

                var headerSpan = destination[..BlockData.HEADER_SIZE];
                headerTemplate.WriteHeader(headerSpan, ciphertextLength);

                Span<byte> nonce = stackalloc byte[NonceSize];
                ComputeNonce(_sendBaseIv, _sendCounter, nonce);

                int written = _sendCipher.Encrypt(
                    plaintext,
                    nonce,
                    headerSpan,
                    destination.Slice(BlockData.HEADER_SIZE, ciphertextLength));

                _sendCounter++;
                return BlockData.HEADER_SIZE + written;
            }
        }

        /// <summary>
        /// Encrypts <paramref name="plaintext"/> against a pre-serialized 24-byte wire header passed as AAD.
        /// </summary>
        public int EncryptPayload(
            ReadOnlySpan<byte> wireHeader24,
            ReadOnlySpan<byte> plaintext,
            Span<byte> ciphertextDestination)
        {
            if (wireHeader24.Length != BlockData.HEADER_SIZE)
            {
                throw new ArgumentException($"Wire header must be exactly {BlockData.HEADER_SIZE} bytes.", nameof(wireHeader24));
            }

            lock (_sendSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_sendCounter >= MaxFrameCount)
                {
                    throw new CryptographicException("Send nonce counter exhausted; tunnel must be re-established.");
                }

                Span<byte> nonce = stackalloc byte[NonceSize];
                ComputeNonce(_sendBaseIv, _sendCounter, nonce);

                int written = _sendCipher.Encrypt(plaintext, nonce, wireHeader24, ciphertextDestination);
                _sendCounter++;
                return written;
            }
        }

        /// <summary>
        /// Decrypts and authenticates <paramref name="ciphertextAndTag"/> using the exact 24-byte wire header
        /// as AAD and the strictly monotonic receive counter. Any header bit-flip, cross-stream splice,
        /// reflection, reorder, drop, or replay throws <see cref="CryptographicException"/>.
        /// </summary>
        public int DecryptPayload(
            ReadOnlySpan<byte> wireHeader24,
            ReadOnlySpan<byte> ciphertextAndTag,
            Span<byte> plaintextDestination)
        {
            if (wireHeader24.Length != BlockData.HEADER_SIZE)
            {
                throw new ArgumentException($"Wire header must be exactly {BlockData.HEADER_SIZE} bytes.", nameof(wireHeader24));
            }

            lock (_receiveSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_receiveCounter >= MaxFrameCount)
                {
                    throw new CryptographicException("Receive nonce counter exhausted; tunnel must be re-established.");
                }

                Span<byte> nonce = stackalloc byte[NonceSize];
                ComputeNonce(_receiveBaseIv, _receiveCounter, nonce);

                int written = _receiveCipher.Decrypt(ciphertextAndTag, nonce, wireHeader24, plaintextDestination);
                _receiveCounter++;
                return written;
            }
        }

        public void Dispose()
        {
            lock (_sendSync)
            {
                lock (_receiveSync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    CryptographicOperations.ZeroMemory(_sendBaseIv);
                    CryptographicOperations.ZeroMemory(_receiveBaseIv);
                    _sendCipher.Dispose();
                    _receiveCipher.Dispose();
                }
            }
        }
    }
}
