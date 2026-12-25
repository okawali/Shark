using Shark.Constants;
using System;
using System.Buffers.Binary;
using System.Text;

namespace Shark.Security.Handshake
{
    /// <summary>
    /// Bounds-checked little-endian wire codec for Shark v9 1-RTT and 0-RTT mutual handshake payloads.
    /// All length prefixes are validated non-negative, within strict upper bounds, and against exact payload size.
    /// </summary>
    public static class HandshakeCodec
    {
        public const int NonceSize = 32;
        public const int AuthTagSize = 32;
        public const int TimestampSize = 8;
        public const int MaxNameLength = 64;
        public const int MaxPublicKeyLength = 256;
        public const byte ServerFlagZeroRttAccepted = 0x01;

        public static byte[] EncodeClientHello(
            ReadOnlySpan<byte> clientNonce,
            string cipherName,
            string authenticatorName,
            ReadOnlySpan<byte> clientEphemeralPublicKey,
            ZeroRttMode zeroRttMode = ZeroRttMode.None,
            uint ticketKeyId = 0,
            ReadOnlySpan<byte> earlyCiphertext = default)
        {
            if (clientNonce.Length != NonceSize)
            {
                throw new ArgumentException($"Client nonce must be {NonceSize} bytes.", nameof(clientNonce));
            }

            if (string.IsNullOrWhiteSpace(cipherName))
            {
                throw new ArgumentException("Cipher name must not be empty.", nameof(cipherName));
            }

            if (string.IsNullOrWhiteSpace(authenticatorName))
            {
                throw new ArgumentException("Authenticator name must not be empty.", nameof(authenticatorName));
            }

            if (clientEphemeralPublicKey.IsEmpty || clientEphemeralPublicKey.Length > MaxPublicKeyLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(clientEphemeralPublicKey),
                    $"Client ephemeral public key must be between 1 and {MaxPublicKeyLength} bytes.");
            }

            if (zeroRttMode != ZeroRttMode.None && earlyCiphertext.IsEmpty)
            {
                throw new ArgumentException("0-RTT CLIENT_HELLO requires non-empty encrypted early payload.", nameof(earlyCiphertext));
            }

            var cipherBytes = Encoding.UTF8.GetBytes(cipherName.Trim().ToLowerInvariant());
            var authBytes = Encoding.UTF8.GetBytes(authenticatorName.Trim().ToLowerInvariant());

            if (cipherBytes.Length is 0 or > MaxNameLength)
            {
                throw new ArgumentOutOfRangeException(nameof(cipherName), $"Cipher name UTF-8 length must be 1..{MaxNameLength} bytes.");
            }

            if (authBytes.Length is 0 or > MaxNameLength)
            {
                throw new ArgumentOutOfRangeException(nameof(authenticatorName), $"Authenticator name UTF-8 length must be 1..{MaxNameLength} bytes.");
            }

            int extraZeroRttLen = zeroRttMode == ZeroRttMode.None ? 0 : 4 + 2 + earlyCiphertext.Length;
            int totalLength = NonceSize + 2 + cipherBytes.Length + 2 + authBytes.Length + 2 + clientEphemeralPublicKey.Length + 1 + extraZeroRttLen;
            if (totalLength > SharkDefaults.PreAuthMaximumBlockLength)
            {
                throw new InvalidOperationException($"Encoded CLIENT_HELLO ({totalLength} bytes) exceeds pre-auth limit of {SharkDefaults.PreAuthMaximumBlockLength} bytes.");
            }

            var buffer = new byte[totalLength];
            var span = buffer.AsSpan();
            int offset = 0;

            clientNonce.CopyTo(span.Slice(offset, NonceSize));
            offset += NonceSize;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)cipherBytes.Length);
            offset += 2;
            cipherBytes.CopyTo(span.Slice(offset, cipherBytes.Length));
            offset += cipherBytes.Length;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)authBytes.Length);
            offset += 2;
            authBytes.CopyTo(span.Slice(offset, authBytes.Length));
            offset += authBytes.Length;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)clientEphemeralPublicKey.Length);
            offset += 2;
            clientEphemeralPublicKey.CopyTo(span.Slice(offset, clientEphemeralPublicKey.Length));
            offset += clientEphemeralPublicKey.Length;

            span[offset++] = (byte)zeroRttMode;

            if (zeroRttMode != ZeroRttMode.None)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), ticketKeyId);
                offset += 4;
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)earlyCiphertext.Length);
                offset += 2;
                earlyCiphertext.CopyTo(span.Slice(offset, earlyCiphertext.Length));
            }

            return buffer;
        }

        public static bool TryDecodeClientHello(
            int sessionId,
            ReadOnlySpan<byte> payload,
            out ClientHelloMessage message)
        {
            message = default;
            if (payload.Length < NonceSize + 7 || payload.Length > SharkDefaults.PreAuthMaximumBlockLength)
            {
                return false;
            }

            int offset = 0;
            var clientNonce = payload.Slice(offset, NonceSize).ToArray();
            offset += NonceSize;

            if (!TryReadLengthPrefixedSlice(payload, ref offset, 1, MaxNameLength, out var cipherSpan))
            {
                return false;
            }

            if (!TryReadLengthPrefixedSlice(payload, ref offset, 1, MaxNameLength, out var authSpan))
            {
                return false;
            }

            if (!TryReadLengthPrefixedSlice(payload, ref offset, 1, MaxPublicKeyLength, out var keySpan))
            {
                return false;
            }

            if (payload.Length - offset < 1)
            {
                return false;
            }

            byte modeByte = payload[offset++];
            if (modeByte > (byte)ZeroRttMode.Ticket)
            {
                return false;
            }

            var mode = (ZeroRttMode)modeByte;
            uint ticketKeyId = 0;
            byte[]? earlyCiphertext = null;

            if (mode != ZeroRttMode.None)
            {
                if (payload.Length - offset < 6)
                {
                    return false;
                }

                ticketKeyId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset, 4));
                offset += 4;

                if (!TryReadLengthPrefixedSlice(payload, ref offset, 1, SharkDefaults.PreAuthMaximumBlockLength, out var earlySpan))
                {
                    return false;
                }

                earlyCiphertext = earlySpan.ToArray();
            }

            if (offset != payload.Length)
            {
                return false;
            }

            message = new ClientHelloMessage(
                sessionId,
                clientNonce,
                Encoding.UTF8.GetString(cipherSpan),
                Encoding.UTF8.GetString(authSpan),
                keySpan.ToArray(),
                mode,
                ticketKeyId,
                earlyCiphertext);
            return true;
        }

        public static byte[] EncodeServerHello(
            ReadOnlySpan<byte> serverNonce,
            ReadOnlySpan<byte> serverEphemeralPublicKey,
            bool zeroRttAccepted,
            uint ticketKeyId,
            ReadOnlySpan<byte> serverStaticPublicKey,
            ReadOnlySpan<byte> serverAuthTag)
        {
            if (serverNonce.Length != NonceSize)
            {
                throw new ArgumentException($"Server nonce must be {NonceSize} bytes.", nameof(serverNonce));
            }

            if (serverEphemeralPublicKey.IsEmpty || serverEphemeralPublicKey.Length > MaxPublicKeyLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(serverEphemeralPublicKey),
                    $"Server ephemeral public key must be between 1 and {MaxPublicKeyLength} bytes.");
            }

            if (serverStaticPublicKey.Length > MaxPublicKeyLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(serverStaticPublicKey),
                    $"Server static public key must be <= {MaxPublicKeyLength} bytes.");
            }

            if (serverAuthTag.Length != AuthTagSize)
            {
                throw new ArgumentException($"Server auth tag must be {AuthTagSize} bytes.", nameof(serverAuthTag));
            }

            int totalLength = NonceSize + 2 + serverEphemeralPublicKey.Length + 1 + 4 + 2 + serverStaticPublicKey.Length + AuthTagSize;
            var buffer = new byte[totalLength];
            var span = buffer.AsSpan();
            int offset = 0;

            serverNonce.CopyTo(span.Slice(offset, NonceSize));
            offset += NonceSize;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)serverEphemeralPublicKey.Length);
            offset += 2;
            serverEphemeralPublicKey.CopyTo(span.Slice(offset, serverEphemeralPublicKey.Length));
            offset += serverEphemeralPublicKey.Length;

            span[offset++] = zeroRttAccepted ? ServerFlagZeroRttAccepted : (byte)0;

            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), ticketKeyId);
            offset += 4;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)serverStaticPublicKey.Length);
            offset += 2;
            if (!serverStaticPublicKey.IsEmpty)
            {
                serverStaticPublicKey.CopyTo(span.Slice(offset, serverStaticPublicKey.Length));
                offset += serverStaticPublicKey.Length;
            }

            serverAuthTag.CopyTo(span.Slice(offset, AuthTagSize));
            return buffer;
        }

        public static bool TryDecodeServerHello(
            int sessionId,
            ReadOnlySpan<byte> payload,
            out ServerHelloMessage message)
        {
            message = default;
            if (sessionId <= 0
                || payload.Length < NonceSize + 2 + 1 + 1 + 4 + 2 + AuthTagSize
                || payload.Length > SharkDefaults.PreAuthMaximumBlockLength)
            {
                return false;
            }

            int offset = 0;
            var serverNonce = payload.Slice(offset, NonceSize).ToArray();
            offset += NonceSize;

            if (!TryReadLengthPrefixedSlice(payload, ref offset, 1, MaxPublicKeyLength, out var ephKeySpan))
            {
                return false;
            }

            if (payload.Length - offset < 1 + 4 + 2 + AuthTagSize)
            {
                return false;
            }

            byte flags = payload[offset++];
            bool zeroRttAccepted = (flags & ServerFlagZeroRttAccepted) != 0;

            uint ticketKeyId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;

            if (!TryReadLengthPrefixedSlice(payload, ref offset, 0, MaxPublicKeyLength, out var staticKeySpan))
            {
                return false;
            }

            if (payload.Length - offset != AuthTagSize)
            {
                return false;
            }

            var serverAuthTag = payload.Slice(offset, AuthTagSize).ToArray();
            message = new ServerHelloMessage(
                sessionId,
                serverNonce,
                ephKeySpan.ToArray(),
                zeroRttAccepted,
                ticketKeyId,
                staticKeySpan.IsEmpty ? [] : staticKeySpan.ToArray(),
                serverAuthTag);
            return true;
        }

        public static byte[] EncodeClientFinish(ReadOnlySpan<byte> clientAuthTag)
        {
            if (clientAuthTag.Length != AuthTagSize)
            {
                throw new ArgumentException($"Client auth tag must be {AuthTagSize} bytes.", nameof(clientAuthTag));
            }

            return clientAuthTag.ToArray();
        }

        public static bool TryDecodeClientFinish(
            int sessionId,
            ReadOnlySpan<byte> payload,
            out ClientFinishMessage message)
        {
            message = default;
            if (sessionId <= 0 || payload.Length != AuthTagSize)
            {
                return false;
            }

            message = new ClientFinishMessage(sessionId, payload.ToArray());
            return true;
        }

        private static bool TryReadLengthPrefixedSlice(
            ReadOnlySpan<byte> payload,
            ref int offset,
            int minLength,
            int maxLength,
            out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (payload.Length - offset < 2)
            {
                return false;
            }

            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            offset += 2;

            if (length < minLength || length > maxLength || payload.Length - offset < length)
            {
                return false;
            }

            slice = payload.Slice(offset, length);
            offset += length;
            return true;
        }
    }
}
