using System;
using System.Net;

namespace Shark.Options
{
    public static class OptionsValidationHelper
    {
        public const int Sha256HashLength = 32;

        /// <summary>
        /// Parses a bind host string into an <see cref="IPAddress"/>, handling <c>localhost</c>,
        /// <c>*</c>, and standard IPv4/IPv6 literals.
        /// </summary>
        public static bool TryParseBindAddress(string? host, out IPAddress address)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                address = IPAddress.Loopback;
                return true;
            }

            var trimmed = host.Trim();
            if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                address = IPAddress.Loopback;
                return true;
            }

            if (trimmed == "*")
            {
                address = IPAddress.IPv6Any;
                return true;
            }

            if (IPAddress.TryParse(trimmed, out var parsed))
            {
                address = parsed;
                return true;
            }

            address = IPAddress.None;
            return false;
        }

        /// <summary>
        /// Parses a hexadecimal SHA-256 certificate thumbprint (with optional <c>:</c>, <c>-</c>,
        /// or whitespace separators) into a 32-byte array.
        /// </summary>
        public static bool TryParseSha256Thumbprint(string? value, out byte[] thumbprint)
        {
            thumbprint = [];
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            Span<char> hex = stackalloc char[Sha256HashLength * 2];
            int count = 0;

            foreach (char c in value)
            {
                if (c is ':' or '-' or ' ' or '\t' or '\r' or '\n')
                {
                    continue;
                }

                if (count >= hex.Length || !Uri.IsHexDigit(c))
                {
                    return false;
                }

                hex[count++] = c;
            }

            if (count != hex.Length)
            {
                return false;
            }

            thumbprint = Convert.FromHexString(hex);
            return true;
        }
    }
}
