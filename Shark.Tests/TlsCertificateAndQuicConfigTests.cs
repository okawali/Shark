using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.Data;
using Shark.DependencyInjection.Extensions;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Plugins;
using Shark.Security;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class TlsCertificateAndQuicConfigTests
    {
        private static (X509Certificate2 Cert, ECDsa Key) CreateExportableTestCertificate(string subjectName)
        {
            var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            var now = DateTimeOffset.UtcNow;
            var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
            return (cert, ecdsa);
        }

        [Fact]
        public void LoadServerCertificate_SupportsPfxWithPassword_CombinedPem_SplitPem_AndEncryptedSplitPem()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "shark-cert-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var (sourceCert, ecdsa) = CreateExportableTestCertificate("CN=shark-manual-test");
                using var _c = sourceCert;
                using var _k = ecdsa;
                byte[] expectedHash = TlsCertificateUtils.GetCertificateSha256(sourceCert);

                // 1. PKCS#12 (.pfx) with password
                string pfxPath = Path.Combine(tempDir, "server.pfx");
                const string pfxPassword = "pfx-secret-password!";
                File.WriteAllBytes(pfxPath, sourceCert.Export(X509ContentType.Pfx, pfxPassword));

                using (var loadedPfx = TlsCertificateUtils.LoadServerCertificate(pfxPath, pfxPassword))
                {
                    Assert.True(loadedPfx.HasPrivateKey);
                    Assert.Equal(expectedHash, TlsCertificateUtils.GetCertificateSha256(loadedPfx));
                }

                // 2. Combined PEM (cert + unencrypted private key in one file)
                string certPem = sourceCert.ExportCertificatePem();
                string keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                string combinedPemPath = Path.Combine(tempDir, "combined.pem");
                File.WriteAllText(combinedPemPath, certPem + "\n" + keyPem);

                using (var loadedCombined = TlsCertificateUtils.LoadServerCertificate(combinedPemPath))
                {
                    Assert.True(loadedCombined.HasPrivateKey);
                    Assert.Equal(expectedHash, TlsCertificateUtils.GetCertificateSha256(loadedCombined));
                }

                // 3. Separate cert.pem + unencrypted key.pem
                string splitCertPath = Path.Combine(tempDir, "cert.pem");
                string splitKeyPath = Path.Combine(tempDir, "key.pem");
                File.WriteAllText(splitCertPath, certPem);
                File.WriteAllText(splitKeyPath, keyPem);

                using (var loadedSplit = TlsCertificateUtils.LoadServerCertificate(splitCertPath, certificatePassword: null, keyPath: splitKeyPath))
                {
                    Assert.True(loadedSplit.HasPrivateKey);
                    Assert.Equal(expectedHash, TlsCertificateUtils.GetCertificateSha256(loadedSplit));
                }

                // 4. Separate cert.pem + password-encrypted key.pem
                const string pemPassword = "encrypted-pem-password!";
                var pbeParams = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000);
                string encryptedKeyPem = ecdsa.ExportEncryptedPkcs8PrivateKeyPem(pemPassword, pbeParams);
                string encKeyPath = Path.Combine(tempDir, "key-enc.pem");
                File.WriteAllText(encKeyPath, encryptedKeyPem);

                using (var loadedEncSplit = TlsCertificateUtils.LoadServerCertificate(splitCertPath, pemPassword, encKeyPath))
                {
                    Assert.True(loadedEncSplit.HasPrivateKey);
                    Assert.Equal(expectedHash, TlsCertificateUtils.GetCertificateSha256(loadedEncSplit));
                }

                // 5. Validation rejects CertificateKeyPath/CertificatePassword without CertificatePath (both options & loader)
                Assert.True(new BindingOptions { CertificateKeyPath = splitKeyPath }.ValidateResult().Failed);
                Assert.Throws<ArgumentException>(() => TlsCertificateUtils.LoadServerCertificate(null, certificatePassword: "pw"));
                Assert.Throws<ArgumentException>(() => TlsCertificateUtils.LoadServerCertificate(null, certificatePassword: null, keyPath: splitKeyPath));

                // 6. Server Program.ConfigureServices binds quic:keyPath/quic:certPassword and fails closed on startup validation
                var badServerCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["pluginRoot"] = TestPaths.PluginsDirectory,
                    ["quic:keyPath"] = splitKeyPath
                }).Build();
                var badServices = new ServiceCollection();
                Shark.Server.Program.ConfigureServices(badServices, badServerCfg);
                using var badSp = badServices.BuildServiceProvider();
                Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
                    () => badSp.GetRequiredService<Microsoft.Extensions.Options.IOptions<BindingOptions>>().Value);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task QuicTransport_LoadsSplitPemCertificateViaQuicConfigAndEnforcesSha256Pinning()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "shark-quic-pem-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var (sourceCert, ecdsa) = CreateExportableTestCertificate("CN=shark-quic-split");
                using var _c = sourceCert;
                using var _k = ecdsa;
                byte[] expectedHash = TlsCertificateUtils.GetCertificateSha256(sourceCert);
                string expectedPinHex = Convert.ToHexString(expectedHash);

                string certPath = Path.Combine(tempDir, "cert.pem");
                string keyPath = Path.Combine(tempDir, "key.pem");
                File.WriteAllText(certPath, sourceCert.ExportCertificatePem());
                File.WriteAllText(keyPath, ecdsa.ExportPkcs8PrivateKeyPem());

                var cfg = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["pluginRoot"] = TestPaths.PluginsDirectory,
                        ["certDir"] = tempDir,
                        ["quic:certPath"] = "${certDir}/cert.pem",
                        ["quic:keyPath"] = "${certDir}/key.pem"
                    })
                    .Build();

                var services = new ServiceCollection();
                services.AddSingleton<IConfiguration>(cfg);
                new PluginLoader("${pluginRoot}").Load(services, cfg);
                using var sp = services.BuildServiceProvider();

                var quic = sp.GetByName<ITransport>("quic");

                await using var listener = await quic.ListenAsync(new BindingOptions
                {
                    EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    Transport = "quic"
                });
                ushort port = (ushort)((IPEndPoint)listener.LocalEndPoint).Port;

                // Matching SHA-256 pin succeeds and exposes identical ChannelBinding
                var acceptTask = listener.AcceptAsync().AsTask();
                await using (var clientConn = await quic.ConnectAsync(new ProxyRemoteOptions
                {
                    Remote = new ServerEndpoint { Address = "127.0.0.1", Port = port },
                    Transport = "quic",
                    ServerCertificateSha256 = expectedPinHex,
                    AllowSelfSignedServerCertificate = false
                }))
                {
                    await using var serverConn = await acceptTask;
                    Assert.Equal(expectedHash, clientConn.ChannelBinding.ToArray());
                    Assert.Equal(expectedHash, serverConn.ChannelBinding.ToArray());
                }

                // Mismatched SHA-256 pin is rejected at TLS handshake
                string wrongPinHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    await using var _ = await quic.ConnectAsync(new ProxyRemoteOptions
                    {
                        Remote = new ServerEndpoint { Address = "127.0.0.1", Port = port },
                        Transport = "quic",
                        ServerCertificateSha256 = wrongPinHex,
                        AllowSelfSignedServerCertificate = false
                    });
                });
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
