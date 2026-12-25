using Shark.Constants;
using Shark.Data;
using Shark.Security.Crypto;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net
{
    /// <summary>
    /// High-performance pooled framing I/O helpers for Shark v9 TCP and stream-based transports.
    /// Guarantees single-write <c>[24B header | body]</c> transmission (no Nagle split writes),
    /// clean EOF detection at frame boundaries, and strict write-lock-ordered AEAD encryption.
    /// </summary>
    [SkipLocalsInit]
    public static class SharkFrameIO
    {
        /// <summary>
        /// Writes a single unencrypted frame (used exclusively during the pre-authentication handshake).
        /// </summary>
        public static async ValueTask WriteUnencryptedBlockAsync(
            Stream stream,
            BlockData block,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            int payloadLength = block.Data.Length;
            int totalLength = checked(BlockData.HEADER_SIZE + payloadLength);
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
            try
            {
                block.WriteHeader(rented.AsSpan(0, BlockData.HEADER_SIZE));
                if (payloadLength > 0)
                {
                    block.Data.Span.CopyTo(rented.AsSpan(BlockData.HEADER_SIZE, payloadLength));
                }

                await stream.WriteAsync(rented.AsMemory(0, totalLength), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Reads an unencrypted frame (used exclusively during the pre-authentication handshake).
        /// Returns <c>null</c> on clean EOF before the first header byte; throws <see cref="SharkException"/>
        /// on truncated or invalid frames.
        /// </summary>
        public static async ValueTask<BlockData?> ReadRawBlockAsync(
            Stream stream,
            int maxAllowedLength,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(BlockData.HEADER_SIZE);
            try
            {
                bool gotHeader = await TryReadHeaderBytesAsync(stream, headerBuf.AsMemory(0, BlockData.HEADER_SIZE), cancellationToken)
                    .ConfigureAwait(false);
                if (!gotHeader)
                {
                    return null;
                }

                if (!BlockData.TryParseHeader(headerBuf.AsSpan(0, BlockData.HEADER_SIZE), maxAllowedLength, out var block))
                {
                    throw new SharkException(
                        $"Invalid Shark v9 block header or payload exceeds allowed limit of {maxAllowedLength} bytes.");
                }

                if (block.Length > 0)
                {
                    byte[] payload = GC.AllocateUninitializedArray<byte>(block.Length);
                    try
                    {
                        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw new SharkException("Unexpected end of stream while reading block payload.", ex);
                    }

                    block.Data = payload;
                }
                else
                {
                    block.Data = Memory<byte>.Empty;
                }

                return block;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
            }
        }

        /// <summary>
        /// Encrypts and writes an authenticated frame while holding <paramref name="writeLock"/> so
        /// strictly monotonic AEAD nonces always match wire write order across concurrent senders.
        /// </summary>
        public static async ValueTask WriteEncryptedBlockAsync(
            Stream stream,
            TunnelCipherSession session,
            BlockData block,
            SemaphoreSlim writeLock,
            bool flush = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(writeLock);

            int totalLength = session.GetEncryptedFrameLength(block.Data.Length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
            bool lockAcquired = false;
            try
            {
                await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;

                int written = session.EncryptFrame(in block, block.Data.Span, rented.AsSpan(0, totalLength));
                await stream.WriteAsync(rented.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                if (flush)
                {
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (lockAcquired)
                {
                    writeLock.Release();
                }

                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Encrypts and writes an authenticated frame for single-writer callers that already enforce
        /// exclusive serialized write access to <paramref name="stream"/>.
        /// </summary>
        public static async ValueTask WriteEncryptedBlockAsync(
            Stream stream,
            TunnelCipherSession session,
            BlockData block,
            bool flush = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(session);

            int totalLength = session.GetEncryptedFrameLength(block.Data.Length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
            try
            {
                int written = session.EncryptFrame(in block, block.Data.Span, rented.AsSpan(0, totalLength));
                await stream.WriteAsync(rented.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                if (flush)
                {
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Reads and decrypts the next authenticated tunnel frame, passing the exact 24-byte wire header
        /// as AEAD associated data. Returns <c>null</c> on clean EOF at a frame boundary.
        /// Throws <see cref="SharkException"/> on truncated/invalid headers and
        /// <see cref="System.Security.Cryptography.CryptographicException"/> on any authentication failure.
        /// </summary>
        public static async ValueTask<BlockData?> ReadEncryptedBlockAsync(
            Stream stream,
            TunnelCipherSession session,
            int maxAllowedLength = SharkDefaults.MaximumBlockLength,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(session);

            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(BlockData.HEADER_SIZE);
            byte[]? cipherBuf = null;
            try
            {
                bool gotHeader = await TryReadHeaderBytesAsync(stream, headerBuf.AsMemory(0, BlockData.HEADER_SIZE), cancellationToken)
                    .ConfigureAwait(false);
                if (!gotHeader)
                {
                    return null;
                }

                if (!BlockData.TryParseHeader(headerBuf.AsSpan(0, BlockData.HEADER_SIZE), maxAllowedLength, out var block))
                {
                    throw new SharkException(
                        $"Invalid Shark v9 block header or payload exceeds allowed limit of {maxAllowedLength} bytes.");
                }

                int wirePayloadLength = block.Length;
                int plaintextLength = session.GetPlaintextLength(wirePayloadLength);

                cipherBuf = ArrayPool<byte>.Shared.Rent(wirePayloadLength);
                try
                {
                    await stream.ReadExactlyAsync(cipherBuf.AsMemory(0, wirePayloadLength), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (EndOfStreamException ex)
                {
                    throw new SharkException("Unexpected end of stream while reading encrypted block payload.", ex);
                }

                byte[] plaintext = plaintextLength == 0
                    ? []
                    : GC.AllocateUninitializedArray<byte>(plaintextLength);

                int decrypted = session.DecryptPayload(
                    headerBuf.AsSpan(0, BlockData.HEADER_SIZE),
                    cipherBuf.AsSpan(0, wirePayloadLength),
                    plaintext);

                block.Data = plaintext.AsMemory(0, decrypted);
                block.Length = decrypted;
                return block;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
                if (cipherBuf is not null)
                {
                    ArrayPool<byte>.Shared.Return(cipherBuf);
                }
            }
        }

        private static async ValueTask<bool> TryReadHeaderBytesAsync(
            Stream stream,
            Memory<byte> headerBuffer,
            CancellationToken cancellationToken)
        {
            int firstRead = await stream.ReadAsync(headerBuffer, cancellationToken).ConfigureAwait(false);
            if (firstRead == 0)
            {
                return false;
            }

            if (firstRead < BlockData.HEADER_SIZE)
            {
                try
                {
                    await stream.ReadExactlyAsync(headerBuffer[firstRead..], cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException ex)
                {
                    throw new SharkException("Unexpected end of stream while reading block header.", ex);
                }
            }

            return true;
        }
    }
}
