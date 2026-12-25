using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Shark.Data
{
    public static class SocksRemoteType
    {
        public const byte IPV4 = 1;
        public const byte DOMAIN = 3;
        public const byte IPV6 = 4;
    }

    // RFC 1928 SOCKS5 address definition
    public class SocksRemote : ICloneable, IEquatable<SocksRemote>
    {
        public const int IPv4HeaderSize = 7;
        public const int IPv6HeaderSize = 19;

        public byte AddressType { set; get; }
        public string Address { set; get; } = string.Empty;
        public ushort Port { set; get; }

        public static SocksRemote Parse(ReadOnlyMemory<byte> buffer, out ReadOnlyMemory<byte> left)
        {
            if (!TryParse(buffer, out var result, out left))
            {
                throw new SharkException("The SOCKS address header is invalid or incomplete.");
            }
            return result!;
        }

        public static bool TryGetHeaderLength(ReadOnlySpan<byte> buffer, out int length)
        {
            length = 0;
            if (buffer.IsEmpty)
            {
                return false;
            }

            switch (buffer[0])
            {
                case SocksRemoteType.IPV4:
                    length = IPv4HeaderSize;
                    break;
                case SocksRemoteType.IPV6:
                    length = IPv6HeaderSize;
                    break;
                case SocksRemoteType.DOMAIN:
                    if (buffer.Length < 2 || buffer[1] == 0)
                    {
                        return false;
                    }
                    length = buffer[1] + 4;
                    break;
                default:
                    return false;
            }

            if (buffer.Length < length)
            {
                length = 0;
                return false;
            }
            return true;
        }

        public static bool TryParse(ReadOnlyMemory<byte> buffer, out SocksRemote? result, out ReadOnlyMemory<byte> left)
        {
            result = null;
            left = buffer;
            if (!TryGetHeaderLength(buffer.Span, out _))
            {
                return false;
            }

            byte addressType = buffer.Span[0];
            if (!TryDecodeAddress(buffer[1..], addressType, out var address, out var other) || other.Length < 2)
            {
                return false;
            }

            result = new SocksRemote
            {
                AddressType = addressType,
                Address = address!,
                Port = BinaryPrimitives.ReadUInt16BigEndian(other.Span)
            };
            left = other[2..];
            return true;
        }

        public int GetByteCount()
        {
            switch (AddressType)
            {
                case SocksRemoteType.IPV4:
                    return IPv4HeaderSize;
                case SocksRemoteType.IPV6:
                    return IPv6HeaderSize;
                case SocksRemoteType.DOMAIN:
                    if (string.IsNullOrEmpty(Address))
                    {
                        throw new SharkException("A SOCKS domain must not be empty.");
                    }
                    int count = Encoding.UTF8.GetByteCount(Address);
                    if (count == 0 || count > byte.MaxValue)
                    {
                        throw new SharkException("A SOCKS domain must contain between 1 and 255 UTF-8 bytes.");
                    }
                    return count + 4;
                default:
                    throw new ArgumentOutOfRangeException(nameof(AddressType));
            }
        }

        public int WriteTo(Span<byte> destination)
        {
            int length = GetByteCount();
            if (destination.Length < length)
            {
                throw new ArgumentException("The destination is too small for the SOCKS address.", nameof(destination));
            }

            destination[0] = AddressType;
            if (AddressType == SocksRemoteType.DOMAIN)
            {
                int domainByteLength = length - 4;
                destination[1] = (byte)domainByteLength;
                Encoding.UTF8.GetBytes(Address, destination.Slice(2, domainByteLength));
            }
            else
            {
                if (!IPAddress.TryParse(Address, out var address))
                {
                    throw new SharkException($"Invalid IP address '{Address}' for SOCKS address type {AddressType}.");
                }
                var family = AddressType == SocksRemoteType.IPV4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
                if (address.AddressFamily != family || !address.TryWriteBytes(destination.Slice(1, length - 3), out _))
                {
                    throw new SharkException("The IP address does not match its SOCKS address type.");
                }
            }
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(length - 2, 2), Port);
            return length;
        }

        public byte[] ToBytes()
        {
            var result = new byte[GetByteCount()];
            WriteTo(result);
            return result;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(
                AddressType,
                Port,
                Address is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Address));
        }

        public override bool Equals(object? obj)
        {
            return obj is SocksRemote other && Equals(other);
        }

        public bool Equals(SocksRemote? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }
            if (other is null)
            {
                return false;
            }
            return AddressType == other.AddressType
                && Port == other.Port
                && StringComparer.OrdinalIgnoreCase.Equals(Address, other.Address);
        }

        public static byte[] EncodeAddress(string address, byte addressType)
        {
            switch (addressType)
            {
                case SocksRemoteType.DOMAIN:
                    if (string.IsNullOrEmpty(address))
                    {
                        throw new SharkException("A SOCKS domain must not be empty.");
                    }
                    int byteCount = Encoding.UTF8.GetByteCount(address);
                    if (byteCount == 0 || byteCount > byte.MaxValue)
                    {
                        throw new SharkException("A SOCKS domain must contain between 1 and 255 UTF-8 bytes.");
                    }
                    var addressBytes = new byte[byteCount + 1];
                    addressBytes[0] = (byte)byteCount;
                    Encoding.UTF8.GetBytes(address, addressBytes.AsSpan(1, byteCount));
                    return addressBytes;

                case SocksRemoteType.IPV4:
                case SocksRemoteType.IPV6:
                    if (!IPAddress.TryParse(address, out var ip))
                    {
                        throw new SharkException($"Invalid IP address '{address}'.");
                    }
                    var expectedFamily = addressType == SocksRemoteType.IPV4
                        ? AddressFamily.InterNetwork
                        : AddressFamily.InterNetworkV6;
                    if (ip.AddressFamily != expectedFamily)
                    {
                        throw new SharkException($"IP address '{address}' does not match SOCKS address type {addressType}.");
                    }
                    return ip.GetAddressBytes();

                default:
                    throw new SharkException($"Unsupported SOCKS address type {addressType}.");
            }
        }

        public static bool TryDecodeAddress(
            ReadOnlyMemory<byte> buffer,
            byte addressType,
            out string? address,
            out ReadOnlyMemory<byte> left)
        {
            address = null;
            left = buffer;

            switch (addressType)
            {
                case SocksRemoteType.IPV4:
                    if (buffer.Length < 4)
                    {
                        return false;
                    }
                    address = new IPAddress(buffer[..4].Span).ToString();
                    left = buffer[4..];
                    return true;

                case SocksRemoteType.DOMAIN:
                    if (buffer.Length < 2)
                    {
                        return false;
                    }
                    int count = buffer.Span[0];
                    if (count == 0 || buffer.Length < count + 1)
                    {
                        return false;
                    }
                    address = Encoding.UTF8.GetString(buffer.Slice(1, count).Span);
                    left = buffer[(count + 1)..];
                    return true;

                case SocksRemoteType.IPV6:
                    if (buffer.Length < 16)
                    {
                        return false;
                    }
                    address = new IPAddress(buffer[..16].Span).ToString();
                    left = buffer[16..];
                    return true;

                default:
                    return false;
            }
        }

        public static string DecodeAddress(ReadOnlyMemory<byte> buffer, byte addressType, out ReadOnlyMemory<byte> left)
        {
            if (!TryDecodeAddress(buffer, addressType, out var address, out left))
            {
                throw new SharkException($"Invalid or truncated SOCKS address for type {addressType}.");
            }
            return address!;
        }

        public SocksRemote Clone()
        {
            return new SocksRemote
            {
                AddressType = AddressType,
                Address = Address,
                Port = Port
            };
        }

        object ICloneable.Clone() => Clone();
    }
}
