using Shark.Client.Proxy.Http.Constants;
using Shark.Data;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shark.Client.Proxy.Http
{
    public enum HttpBodyFraming : byte
    {
        None = 0,
        ContentLength = 1,
        Chunked = 2
    }

    public sealed class HttpProxyRequest
    {
        private readonly List<KeyValuePair<string, string>> _headers = new(16);
        private string _path = "/";
        private string _canonicalHostHeader = string.Empty;
        private bool _hasContentLength;
        private long _contentLength;
        private bool _hasTransferEncoding;
        private bool _sawChunkedEncoding;
        private string? _lastTransferEncodingToken;

        public string Version { get; private set; } = string.Empty;
        public string Method { get; private set; } = string.Empty;
        public HostData HostData { get; } = new();
        public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers;
        public bool IsConnect => string.Equals(Method, HttpProxy.METHOD, StringComparison.Ordinal);
        public HttpBodyFraming BodyFraming { get; private set; } = HttpBodyFraming.None;
        public long ContentLength { get; private set; }

        public bool ParseFirstLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            int firstSpace = line.IndexOf(' ');
            if (firstSpace <= 0)
            {
                return false;
            }

            int secondSpace = line.IndexOf(' ', firstSpace + 1);
            if (secondSpace <= firstSpace + 1 || line.IndexOf(' ', secondSpace + 1) >= 0)
            {
                return false;
            }

            string method = line[..firstSpace];
            string target = line[(firstSpace + 1)..secondSpace];
            string version = line[(secondSpace + 1)..];

            if (!IsValidToken(method) || !IsValidHttpVersion(version))
            {
                return false;
            }

            Method = method;
            Version = version;
            return ParseTarget(target);
        }

        public bool ParseHeader(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }

            ReadOnlySpan<char> nameSpan = line.AsSpan(0, colon);
            if (!IsValidToken(nameSpan))
            {
                return false;
            }

            string value = line[(colon + 1)..].Trim(' ', '\t');
            if (!IsValidHeaderValue(value))
            {
                return false;
            }

            string name = line[..colon];

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!ProcessContentLengthHeader(value))
                {
                    return false;
                }
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (!ProcessTransferEncodingHeader(value))
                {
                    return false;
                }
            }

            _headers.Add(new KeyValuePair<string, string>(name, value));
            return true;
        }

        /// <summary>
        /// Validates cross-header invariants (such as final <c>Transfer-Encoding: chunked</c> per RFC 9112 §6.3)
        /// once the terminating empty header line has been received.
        /// </summary>
        public bool FinalizeHeaders()
        {
            if (_hasTransferEncoding)
            {
                if (_hasContentLength)
                {
                    return false;
                }

                if (!string.Equals(_lastTransferEncodingToken, "chunked", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                BodyFraming = HttpBodyFraming.Chunked;
                ContentLength = 0;
                return true;
            }

            if (_hasContentLength)
            {
                BodyFraming = HttpBodyFraming.ContentLength;
                ContentLength = _contentLength;
                return true;
            }

            BodyFraming = HttpBodyFraming.None;
            ContentLength = 0;
            return true;
        }

        public byte[] GenerateHttpHeader()
        {
            // RFC 9110 §7.6.1: collect all custom hop-by-hop header names nominated by Connection / Proxy-Connection.
            HashSet<string>? hopByHop = null;
            foreach (var header in _headers)
            {
                if (header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                {
                    hopByHop ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string token in header.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (token.Length > 0)
                        {
                            hopByHop.Add(token);
                        }
                    }
                }
            }

            var writer = new ArrayBufferWriter<byte>(512);
            AppendAscii(writer, Method);
            AppendAscii(writer, " ");
            AppendAscii(writer, _path);
            AppendAscii(writer, " ");
            AppendAscii(writer, Version);
            AppendAscii(writer, "\r\n");

            // RFC 9112 §3.2.2: always canonicalize Host to the target URI's authority (IDN punycode for non-IPv6).
            if (!string.IsNullOrEmpty(_canonicalHostHeader))
            {
                AppendAscii(writer, "Host: ");
                AppendAscii(writer, _canonicalHostHeader);
                AppendAscii(writer, "\r\n");
            }

            foreach (var header in _headers)
            {
                if (ShouldStripHeader(header.Key, header.Value, hopByHop))
                {
                    continue;
                }

                AppendAscii(writer, header.Key);
                AppendAscii(writer, ": ");
                AppendAscii(writer, header.Value);
                AppendAscii(writer, "\r\n");
            }

            // Force Connection: close on plain-HTTP proxy requests to prevent Keep-Alive cross-origin reuse.
            AppendAscii(writer, "Connection: close\r\n\r\n");
            return writer.WrittenSpan.ToArray();
        }

        private bool ProcessContentLengthHeader(string value)
        {
            // RFC 9112 §6.3 #3: reject ambiguous Transfer-Encoding + Content-Length (CL.TE request smuggling).
            if (_hasTransferEncoding)
            {
                return false;
            }

            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            // Allow comma-separated identical non-negative integers per RFC 9112 §6.3 #5, reject any mismatch.
            string[] parts = value.Split(',');
            foreach (string rawPart in parts)
            {
                string trimmed = rawPart.Trim(' ', '\t');
                if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed))
                {
                    return false;
                }

                if (_hasContentLength && _contentLength != parsed)
                {
                    return false;
                }

                _hasContentLength = true;
                _contentLength = parsed;
            }

            BodyFraming = HttpBodyFraming.ContentLength;
            ContentLength = _contentLength;
            return true;
        }

        private bool ProcessTransferEncodingHeader(string value)
        {
            // RFC 9112 §6.3 #3: reject ambiguous Transfer-Encoding + Content-Length, and reject TE on HTTP/1.0.
            if (_hasContentLength || !string.Equals(Version, HttpProxy.VERSION, StringComparison.Ordinal))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            bool foundToken = false;
            foreach (string rawToken in value.Split(','))
            {
                string token = rawToken.Trim(' ', '\t');
                if (token.Length == 0)
                {
                    continue;
                }

                if (!IsValidToken(token))
                {
                    return false;
                }

                // RFC 9112 §6.3 #3: chunked must only appear once and only as the final transfer coding.
                if (_sawChunkedEncoding)
                {
                    return false;
                }

                if (token.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    _sawChunkedEncoding = true;
                }

                _lastTransferEncodingToken = token;
                foundToken = true;
            }

            if (!foundToken)
            {
                return false;
            }

            _hasTransferEncoding = true;
            BodyFraming = _sawChunkedEncoding ? HttpBodyFraming.Chunked : HttpBodyFraming.None;
            ContentLength = 0;
            return true;
        }

        private static bool ShouldStripHeader(string name, string value, HashSet<string>? hopByHop)
        {
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Authentication-Info", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (name.Equals("TE", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("trailers", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (hopByHop is not null && hopByHop.Contains(name))
            {
                return true;
            }

            return false;
        }

        private bool ParseTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                return false;
            }

            if (IsConnect)
            {
                return ParseConnectAuthority(target);
            }

            return ParseAbsoluteHttpUri(target);
        }

        private bool ParseConnectAuthority(string authority)
        {
            if (authority.Contains("://", StringComparison.Ordinal)
                || authority.IndexOfAny(['/', '?', '#', '@', ' ', '\t']) >= 0)
            {
                return false;
            }

            int colonIndex = authority.LastIndexOf(':');
            if (colonIndex <= 0 || colonIndex == authority.Length - 1)
            {
                return false;
            }

            int closingBracket = authority.LastIndexOf(']');
            if (closingBracket >= 0 && colonIndex < closingBracket)
            {
                return false;
            }

            if (!ushort.TryParse(authority.AsSpan(colonIndex + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort explicitPort)
                || explicitPort == 0)
            {
                return false;
            }

            if (!Uri.TryCreate($"http://{authority}", UriKind.Absolute, out var uri)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || uri.Port != explicitPort
                || string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            string normalizedHost = NormalizeHost(uri);
            if (string.IsNullOrWhiteSpace(normalizedHost))
            {
                return false;
            }

            HostData.Address = normalizedHost;
            HostData.Port = explicitPort;
            HostData.Type = RemoteType.Tcp;
            return true;
        }

        private bool ParseAbsoluteHttpUri(string requestTarget)
        {
            // Reject origin-form ("/admin") and asterisk-form ("*") targets that would cause localhost SSRF.
            if (!Uri.TryCreate(requestTarget, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port <= 0 || uri.Port > ushort.MaxValue)
            {
                return false;
            }

            string normalizedHost = NormalizeHost(uri);
            if (string.IsNullOrWhiteSpace(normalizedHost))
            {
                return false;
            }

            HostData.Address = normalizedHost;
            HostData.Port = (ushort)uri.Port;
            HostData.Type = RemoteType.Tcp;

            string pathAndQuery = uri.PathAndQuery;
            _path = string.IsNullOrEmpty(pathAndQuery) ? "/" : pathAndQuery;

            string hostText = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
            _canonicalHostHeader = uri.IsDefaultPort ? hostText : $"{hostText}:{uri.Port}";
            return true;
        }

        private static string NormalizeHost(Uri uri)
        {
            return uri.HostNameType == UriHostNameType.IPv6
                ? uri.Host.Trim('[', ']')
                : uri.IdnHost;
        }

        private static bool IsValidHttpVersion(string version)
        {
            return version.Length == 8
                && version.StartsWith("HTTP/", StringComparison.Ordinal)
                && char.IsAsciiDigit(version[5])
                && version[6] == '.'
                && char.IsAsciiDigit(version[7]);
        }

        private static bool IsValidToken(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return false;
            }

            foreach (char c in value)
            {
                if (c <= 0x20 || c >= 0x7F || "()<>@,;:\\\"/[]?={}".IndexOf(c) >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsValidHeaderValue(ReadOnlySpan<char> value)
        {
            foreach (char c in value)
            {
                if (c == '\r' || c == '\n' || c == 0x7F || (c < 0x20 && c != '\t'))
                {
                    return false;
                }
            }

            return true;
        }

        private static void AppendAscii(ArrayBufferWriter<byte> writer, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            int byteCount = Encoding.Latin1.GetByteCount(value);
            Span<byte> span = writer.GetSpan(byteCount);
            int written = Encoding.Latin1.GetBytes(value, span);
            writer.Advance(written);
        }
    }
}
