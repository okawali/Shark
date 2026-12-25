using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.DependencyInjection.Extensions;
using Shark.Net.Transport;
using Shark.Plugins;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using System;
using System.Collections.Generic;
using Xunit;

namespace Shark.Tests
{
    public sealed class PluginAndDiTests
    {
        [Fact]
        public void NamedServiceFactory_FailsClosedOnUnknownExplicitNamesAndFallsBackOnlyOnNullOrEmpty()
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(cfg);
            // Load with no external plugins (only DefaultPlugin)
            new PluginLoader(null).Load(services, cfg);
            using var sp = services.BuildServiceProvider();

            // Null/whitespace -> default fallbacks
            Assert.Equal("tcp", sp.GetByName<ITransport>(null).Name);
            Assert.Equal("tcp", sp.GetByName<ITransport>("   ").Name);
            Assert.Equal("aes-256-gcm", sp.GetByName<ISymmetricCipher>("").Name);
            Assert.Equal("hkdf", sp.GetByName<IKeyMaterialDeriver>(null).Name);
            Assert.Equal("none", sp.GetByName<IAuthenticator>(null).Name);

            // Explicit unknown names -> fail closed with InvalidOperationException
            Assert.Throws<InvalidOperationException>(() => sp.GetByName<ITransport>("quic"));
            Assert.Throws<InvalidOperationException>(() => sp.GetByName<ISymmetricCipher>("aes-256-cbc"));
            Assert.Throws<InvalidOperationException>(() => sp.GetByName<IAuthenticator>("simpel"));
            Assert.Throws<InvalidOperationException>(() => sp.GetByName<IKeyMaterialDeriver>("md5"));

            // CreateCipherPair returns distinct Transient instances
            using var scope = sp.CreateScope();
            var (sendCipher, recvCipher) = scope.ServiceProvider.CreateCipherPair("aes-256-gcm");
            Assert.NotSame(sendCipher, recvCipher);
        }

        [Fact]
        public void PluginLoader_LoadsSimpleAuthAndQuicPluginsAndPreservesSingletonsAcrossScopeDisposal()
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["pluginRoot"] = TestPaths.PluginsDirectory,
                ["simpleAuth:user"] = "bob",
                ["simpleAuth:password"] = "plugin-test-pass"
            }).Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(cfg);
            new PluginLoader("${pluginRoot}").Load(services, cfg);
            using var sp = services.BuildServiceProvider();

            IAuthenticator auth1;
            IKeyMaterialDeriver scrypt1;
            ITransport quic1;
            using (var scope1 = sp.CreateScope())
            {
                auth1 = scope1.ServiceProvider.GetByName<IAuthenticator>("simple");
                scrypt1 = scope1.ServiceProvider.GetByName<IKeyMaterialDeriver>("scrypt");
                quic1 = scope1.ServiceProvider.GetByName<ITransport>("quic");

                Assert.Equal("simple", auth1.Name);
                Assert.True(auth1.RequiresAuthentication);
                Assert.Equal(32, auth1.GetPreSharedKey().Length);
                Assert.Equal("scrypt", scrypt1.Name);
                Assert.Equal("quic", quic1.Name);
                Assert.True(quic1.SupportsNativeStreamMultiplexing);
            }

            // After scope1 is disposed, singleton plugin services remain healthy and identical!
            using (var scope2 = sp.CreateScope())
            {
                var auth2 = scope2.ServiceProvider.GetByName<IAuthenticator>("simple");
                var scrypt2 = scope2.ServiceProvider.GetByName<IKeyMaterialDeriver>("scrypt");
                var quic2 = scope2.ServiceProvider.GetByName<ITransport>("quic");

                Assert.Same(auth1, auth2);
                Assert.Same(scrypt1, scrypt2);
                Assert.Same(quic1, quic2);
                Assert.Equal(32, auth2.GetPreSharedKey().Length);
            }
        }
    }
}
