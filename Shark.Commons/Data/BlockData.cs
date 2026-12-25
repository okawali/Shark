using Shark.Constants;
using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Shark.Data
{
    /// <summary>
    /// Represents a Shark v9 tunnel frame with a canonical 24-byte little-endian header.
    /// Header layout:
    ///   [0..1]   ushort Magic       (0x534B, 'S','K')
    ///   [2]      byte   Version     (9)
    ///   [3]      byte   Type        (<see cref="BlockType"/>)
    ///   [4..7]   int    Id
    ///   [8..11]  int    Flags
    ///   [12..15] int    BlockNumber
    ///   [16..19] int    Reserved
    ///   [20..23] int    Length
    /// </summary>
    public struct BlockData
    {
        public const int HEADER_SIZE = 24;
        public const ushort MAGIC = SharkDefaults.ProtocolMagic;
        public const byte VERSION = SharkDefaults.ProtocolVersion;

        public ushort Magic;
        public byte Version;
        public byte Type;
        public int Id;
        public int Flags;
        public int BlockNumber;
        public int Reserved;
        public int Length;

        public Memory<byte> Data;

        public readonly bool IsValid => Type != BlockType.INVALID;

        /// <summary>
        /// Writes the canonical 24-byte little-endian header into <paramref name="destination"/>,
        /// updating <see cref="Magic"/>, <see cref="Version"/>, and <see cref="Length"/> from <see cref="Data"/>.
        /// </summary>
        public void WriteHeader(Span<byte> destination)
        {
            int length = Data.Length;
            Magic = MAGIC;
            Version = VERSION;
            Length = length;
            WriteHeaderCore(destination, Type, Id, Flags, BlockNumber, Reserved, length);
        }

        /// <summary>
        /// Writes the canonical 24-byte little-endian header into <paramref name="destination"/>
        /// using an explicit wire <paramref name="payloadLength"/> (for example, ciphertext + AEAD tag length).
        /// </summary>
        public readonly void WriteHeader(Span<byte> destination, int payloadLength)
        {
            WriteHeaderCore(destination, Type, Id, Flags, BlockNumber, Reserved, payloadLength);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteHeaderCore(
            Span<byte> destination,
            byte type,
            int id,
            int flags,
            int blockNumber,
            int reserved,
            int length)
        {
            if ((uint)destination.Length < HEADER_SIZE)
            {
                throw new ArgumentException(
                    $"Header destination must be at least {HEADER_SIZE} bytes.",
                    nameof(destination));
            }

            if ((uint)length > SharkDefaults.MaximumBlockLength)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(length),
                    length,
                    $"Block length exceeds the maximum of {SharkDefaults.MaximumBlockLength} bytes.");
            }

            ref byte dst = ref MemoryMarshal.GetReference(destination);
            if (BitConverter.IsLittleEndian)
            {
                Unsafe.WriteUnaligned(ref dst, MAGIC);
                Unsafe.Add(ref dst, 2) = VERSION;
                Unsafe.Add(ref dst, 3) = type;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), id);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), flags);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 12), blockNumber);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 16), reserved);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 20), length);
            }
            else
            {
                Unsafe.WriteUnaligned(ref dst, BinaryPrimitives.ReverseEndianness(MAGIC));
                Unsafe.Add(ref dst, 2) = VERSION;
                Unsafe.Add(ref dst, 3) = type;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), BinaryPrimitives.ReverseEndianness(id));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), BinaryPrimitives.ReverseEndianness(flags));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 12), BinaryPrimitives.ReverseEndianness(blockNumber));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 16), BinaryPrimitives.ReverseEndianness(reserved));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 20), BinaryPrimitives.ReverseEndianness(length));
            }
        }

        public static bool TryParseHeader(ReadOnlySpan<byte> headerBuffer, out BlockData result)
            => TryParseHeader(headerBuffer, SharkDefaults.MaximumBlockLength, out result);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryParseHeader(ReadOnlySpan<byte> headerBuffer, int maxAllowedLength, out BlockData result)
        {
            if ((uint)headerBuffer.Length < HEADER_SIZE || maxAllowedLength < 0)
            {
                result = new BlockData { Type = BlockType.INVALID };
                return false;
            }

            int effectiveMax = Math.Min(maxAllowedLength, SharkDefaults.MaximumBlockLength);
            ref byte src = ref MemoryMarshal.GetReference(headerBuffer);

            ushort magic;
            byte version = Unsafe.Add(ref src, 2);
            byte type = Unsafe.Add(ref src, 3);
            int id;
            int flags;
            int blockNumber;
            int reserved;
            int length;

            if (BitConverter.IsLittleEndian)
            {
                magic = Unsafe.ReadUnaligned<ushort>(ref src);
                id = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 4));
                flags = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 8));
                blockNumber = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 12));
                reserved = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 16));
                length = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 20));
            }
            else
            {
                magic = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref src));
                id = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 4)));
                flags = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 8)));
                blockNumber = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 12)));
                reserved = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 16)));
                length = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref src, 20)));
            }

            if (magic != MAGIC || version != VERSION || type == BlockType.INVALID || (uint)length > (uint)effectiveMax)
            {
                result = new BlockData { Type = BlockType.INVALID };
                return false;
            }

            result = new BlockData
            {
                Magic = magic,
                Version = version,
                Type = type,
                Id = id,
                Flags = flags,
                BlockNumber = blockNumber,
                Reserved = reserved,
                Length = length
            };
            return true;
        }

        public override readonly string ToString() => $"{Id}:{Type}:{BlockNumber}:{Length}";
    }
}
