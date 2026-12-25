using Shark.Options;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Shark.Security
{
    /// <summary>
    /// Reusable TLS 1.3 certificate provisioning, SHA-256 channel binding, and certificate pinning helpers
    /// for TLS-backed <see cref="Net.Transport.ITransport"/> plugins (such as <c>Shark.Quic</c>).
    /// </summary>
    public static class TlsCertificateUtils
    {
        private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

        /// <summary>
        /// Generates an ephemeral self-signed ECDSA P-256 certificate round-tripped through PKCS#12
        /// so Windows Schannel, OpenSSL, and Apple Security frameworks can all use the private key.
        /// </summary>
        public static X509Certificate2 CreateEphemeralSelfSignedCertificate(string subjectName = "CN=shark-tls")
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));

            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddDnsName("shark-tls");
            sanBuilder.AddDnsName("shark-quic");
            sanBuilder.AddDnsName("localhost");
            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(sanBuilder.Build());

            var now = DateTimeOffset.UtcNow;
            using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));

            byte[] pfx = ephemeral.Export(X509ContentType.Pfx);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, password: null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }

        /// <summary>
        /// Loads a server certificate from a <c>.pfx</c>/<c>.p12</c> or PEM file (combined or with an optional separate
        /// <paramref name="keyPath"/> and optional <paramref name="certificatePassword"/> for encrypted keys),
        /// or generates an ephemeral self-signed certificate when <paramref name="certificatePath"/> is null or whitespace.
        /// </summary>
        public static X509Certificate2 LoadServerCertificate(
            string? certificatePath,
            string? certificatePassword = null,
            string? keyPath = null)
        {
            if (string.IsNullOrWhiteSpace(certificatePath))
            {
                if (!string.IsNullOrWhiteSpace(keyPath))
                {
                    throw new ArgumentException("A TLS private key path cannot be specified without a certificate path.", nameof(keyPath));
                }

                if (!string.IsNullOrEmpty(certificatePassword))
                {
                    throw new ArgumentException("A TLS certificate password cannot be specified without a certificate path.", nameof(certificatePassword));
                }

                return CreateEphemeralSelfSignedCertificate();
            }

            if (!File.Exists(certificatePath))
            {
                throw new FileNotFoundException($"TLS server certificate file not found: '{certificatePath}'.", certificatePath);
            }

            X509Certificate2 cert;
            string extension = Path.GetExtension(certificatePath);
            if (extension.Equals(".pem", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".crt", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".cer", StringComparison.OrdinalIgnoreCase))
            {
                string? resolvedKeyPath = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath;
                if (resolvedKeyPath is not null && !File.Exists(resolvedKeyPath))
                {
                    throw new FileNotFoundException($"TLS server private key file not found: '{resolvedKeyPath}'.", resolvedKeyPath);
                }

                var pemCert = !string.IsNullOrEmpty(certificatePassword)
                    ? X509Certificate2.CreateFromEncryptedPemFile(certificatePath, certificatePassword, resolvedKeyPath)
                    : X509Certificate2.CreateFromPemFile(certificatePath, resolvedKeyPath);

                if (OperatingSystem.IsWindows())
                {
                    // Windows Schannel requires an ephemeral PKCS#12 round-trip so CNG exposes the private key handle.
                    using (pemCert)
                    {
                        byte[] pfx = pemCert.Export(X509ContentType.Pfx);
                        try
                        {
                            cert = X509CertificateLoader.LoadPkcs12(pfx, password: null);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(pfx);
                        }
                    }
                }
                else
                {
                    cert = pemCert;
                }
            }
            else
            {
                cert = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword);
            }

            if (!cert.HasPrivateKey)
            {
                cert.Dispose();
                throw new SharkException($"TLS server certificate '{certificatePath}' does not contain a private key.");
            }

            return cert;
        }

        /// <summary>
        /// Returns the 32-byte SHA-256 digest of <paramref name="certificate"/> for transport channel binding
        /// and certificate pinning.
        /// </summary>
        public static byte[] GetCertificateSha256(X509Certificate certificate)
        {
            ArgumentNullException.ThrowIfNull(certificate);
            return certificate.GetCertHash(HashAlgorithmName.SHA256);
        }

        /// <summary>
        /// Validates a server TLS certificate against an optional pinned SHA-256 thumbprint or OS CA trust chain.
        /// </summary>
        public static bool ValidateServerCertificate(
            X509Certificate? certificate,
            SslPolicyErrors sslPolicyErrors,
            string? pinnedSha256Thumbprint,
            bool allowSelfSigned)
        {
            if (certificate is null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(pinnedSha256Thumbprint))
            {
                if (!OptionsValidationHelper.TryParseSha256Thumbprint(pinnedSha256Thumbprint, out var expectedHash))
                {
                    return false;
                }

                var actualHash = GetCertificateSha256(certificate);
                return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
            }

            if (!allowSelfSigned)
            {
                return sslPolicyErrors == SslPolicyErrors.None;
            }

            return true;
        }

        public static bool ValidateServerCertificate(
            X509Certificate? certificate,
            SslPolicyErrors sslPolicyErrors,
            ProxyRemoteOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return ValidateServerCertificate(
                certificate,
                sslPolicyErrors,
                options.ServerCertificateSha256,
                options.AllowSelfSignedServerCertificate);
        }
    }
}
