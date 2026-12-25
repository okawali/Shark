using Microsoft.Extensions.Configuration;
using Shark.Data;
using Shark.Options;
using Shark.Plugins.Configuration;
using Shark.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Shark.Tests
{
    public sealed class ConfigAndUtilsTests
    {
        [Fact]
        public void YamlConfigurationProvider_ParsesMappingsSequencesNullsAndQuotedScalars()
        {
            const string yaml = """
                plainTilde: ~
                plainNull: null
                plainEmpty:
                quotedTilde: "~"
                quotedNull: "null"
                quotedEmpty: ""
                nested:
                  host: 127.0.0.1
                  port: 12306
                emptyObj: {}
                emptyArr: []
                list:
                  - alpha
                  - beta
                """;

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
            var config = new ConfigurationBuilder().AddYamlStream(stream).Build();

            Assert.Null(config["plainTilde"]);
            Assert.Null(config["plainNull"]);
            Assert.Null(config["plainEmpty"]);
            Assert.Equal("~", config["quotedTilde"]);
            Assert.Equal("null", config["quotedNull"]);
            Assert.Equal(string.Empty, config["quotedEmpty"]);
            Assert.Equal("127.0.0.1", config["nested:host"]);
            Assert.Equal("12306", config["NESTED:PORT"]);
            Assert.Equal("alpha", config["list:0"]);
            Assert.Equal("beta", config["list:1"]);
        }

        [Fact]
        public void YamlConfigurationProvider_ParsesRealRepoConfigYml()
        {
            string configPath = Path.Combine(TestPaths.RepoRoot, "config.yml");
            var config = new ConfigurationBuilder()
                .AddYamlFile(configPath, optional: false, reloadOnChange: false)
                .Build();

            Assert.Null(config["backlog"]);
            Assert.Equal("aes-256-gcm", config["shark:crypto"]);
            Assert.Equal("tcp", config["shark:transport"]);
            Assert.Equal("12306", config["shark:port"]);
            Assert.Equal("1080", config["client:port"]);
        }

        [Fact]
        public void YamlConfigurationProvider_RejectsDuplicateCaseInsensitiveKeys()
        {
            const string yaml = """
                shark:
                  host: 127.0.0.1
                  Host: 0.0.0.0
                """;

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
            Assert.Throws<FormatException>(() => new ConfigurationBuilder().AddYamlStream(stream).Build());
        }

        [Fact]
        public void YamlConfigurationProvider_HandlesEmptyAndCommentsOnlyFiles()
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes("# comments only\n\n"));
            var config = new ConfigurationBuilder().AddYamlStream(stream).Build();
            Assert.Empty(config.AsEnumerable());
        }

        [Fact]
        public void PathUtils_ResolvePath_HandlesMultipleVarsWindowsDollarPathsAndMissingKeys()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["appRoot"] = @"\\host\c$\$1\$&\shark",
                    ["sub"] = "plugins"
                })
                .Build();

            string resolved = PathUtils.ResolvePath("${appRoot}/${sub}/${unknown}", config);
            Assert.Equal(@"\\host\c$\$1\$&\shark/plugins/${unknown}", resolved);
            Assert.Equal("${appRoot}", PathUtils.ResolvePath("${appRoot}", null));
            Assert.False(string.IsNullOrEmpty(PathUtils.GetApplicationRoot()));
        }

        [Fact]
        public async Task RandomIdGenerator_IsThreadSafeNonZeroAndWrapsCleanly()
        {
            var bag = new ConcurrentBag<int>();
            var tasks = new Task[8];
            for (int t = 0; t < tasks.Length; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < 500; i++)
                    {
                        bag.Add(RandomIdGenerator.NewId());
                    }
                });
            }

            await Task.WhenAll(tasks);
            Assert.All(bag, id => Assert.True(id > 0));

            int state = int.MaxValue - 1;
            Assert.Equal(int.MaxValue, RandomIdGenerator.NextStreamId(ref state));
            Assert.Equal(1, RandomIdGenerator.NextStreamId(ref state));
            Assert.Equal(2, RandomIdGenerator.NextStreamId(ref state));
        }

        [Fact]
        public void SocksRemote_RoundTripsEqualsCaseInsensitiveAndRejectsOversizedOrTruncated()
        {
            var a = new SocksRemote { AddressType = SocksRemoteType.DOMAIN, Address = "Example.COM", Port = 443 };
            var b = new SocksRemote { AddressType = SocksRemoteType.DOMAIN, Address = "example.com", Port = 443 };

            Assert.True(a.Equals(b));
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
            Assert.False(a.Equals(null));

            byte[] encoded = a.ToBytes();
            var parsed = SocksRemote.Parse(encoded, out var left);
            Assert.Equal(b, parsed);
            Assert.True(left.IsEmpty);

            // >255 UTF-8 byte domain must throw SharkException instead of truncating
            Assert.Throws<SharkException>(() => SocksRemote.EncodeAddress(new string('x', 256), SocksRemoteType.DOMAIN));
            Assert.Throws<SharkException>(() => new SocksRemote { AddressType = SocksRemoteType.DOMAIN, Address = new string('é', 128), Port = 80 }.ToBytes());

            // Truncated spans rejected
            Assert.False(SocksRemote.TryParse(encoded.AsMemory(0, 3), out _, out _));
            Assert.Throws<SharkException>(() => SocksRemote.DecodeAddress(new byte[2], SocksRemoteType.IPV4, out _));
            Assert.Throws<SharkException>(() => SocksRemote.DecodeAddress(new byte[8], SocksRemoteType.IPV6, out _));
        }

        [Fact]
        public void OptionsValidationHelper_AndOptionsValidators_EnforceBounds()
        {
            Assert.True(OptionsValidationHelper.TryParseBindAddress("localhost", out var lo) && lo.Equals(IPAddress.Loopback));
            Assert.True(OptionsValidationHelper.TryParseBindAddress("*", out var any6) && any6.Equals(IPAddress.IPv6Any));
            Assert.True(OptionsValidationHelper.TryParseBindAddress("127.0.0.1", out var v4) && v4.Equals(IPAddress.Loopback));
            Assert.False(OptionsValidationHelper.TryParseBindAddress("not-an-ip.example", out _));

            string validHex = new('A', 64);
            Assert.True(OptionsValidationHelper.TryParseSha256Thumbprint(validHex, out var bytes) && bytes.Length == 32);
            Assert.False(OptionsValidationHelper.TryParseSha256Thumbprint("ZZZ", out _));

            Assert.True(new BindingOptions { Backlog = 0 }.ValidateResult().Failed);
            Assert.True(new ProxyRemoteOptions { MaxClientCount = -1 }.ValidateResult().Failed);
            Assert.True(new ProxyRemoteOptions { ServerCertificateSha256 = "not-hex" }.ValidateResult().Failed);
            Assert.True(new ProxyRemoteOptions { Remote = new ServerEndpoint { Address = "", Port = 12306 } }.ValidateResult().Failed);
            Assert.True(new ProxyRemoteOptions { Remote = new ServerEndpoint { Address = "127.0.0.1", Port = 0 } }.ValidateResult().Failed);
            Assert.True(new ProxyRemoteOptions().ValidateResult().Succeeded);

            var quicEp = new ServerEndpoint { Address = "www.norgerman.com", Port = 8654 };
            Assert.Equal("www.norgerman.com:8654", quicEp.ToString());
            Assert.Equal("www.norgerman.com:8654/quic", quicEp.ToString("quic"));
            Assert.Equal(quicEp, new ServerEndpoint { Address = "WWW.NORGERMAN.COM", Port = 8654 });
            Assert.Equal(quicEp.GetHashCode(), new ServerEndpoint { Address = "WWW.NORGERMAN.COM", Port = 8654 }.GetHashCode());
            Assert.Equal("[::1]:12306/quic", new ServerEndpoint { Address = "::1", Port = 12306 }.ToString("quic"));
            Assert.Throws<SharkException>(() => new ServerEndpoint { Address = " ", Port = 12306 }.Validate());
            Assert.Throws<SharkException>(() => new ServerEndpoint { Address = "127.0.0.1", Port = 0 }.Validate());
        }

        [Fact]
        public void ExplicitMissingConfigFile_FailsClosedOnBothClientAndServer()
        {
            string missingPath = Path.Combine(Path.GetTempPath(), "shark-missing-" + Guid.NewGuid().ToString("N") + ".yml");

            Assert.Throws<FileNotFoundException>(() =>
                Shark.Client.Program.CreateHostBuilder([], missingPath, registerHostedService: false, configOptional: false).Build());

            Assert.Throws<FileNotFoundException>(() =>
                Shark.Server.Program.CreateHostBuilder([], explicitConfigPath: missingPath).Build());
        }
    }
}
