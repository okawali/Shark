using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shark.DependencyInjection;
using Shark.Net.Transport;
using Shark.Plugins.Internal;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Security.Handshake;

namespace Shark.Plugins
{
    internal sealed class DefaultPlugin : IPlugin
    {
        public void Configure(
            IServiceCollection services,
            IConfiguration configuration,
            NamedServiceFactoryBuilder<ISymmetricCipher> cipher,
            NamedServiceFactoryBuilder<IKeyMaterialDeriver> keyMaterialDeriver,
            NamedServiceFactoryBuilder<IAuthenticator> authenticator,
            NamedServiceFactoryBuilder<ITransport> transport)
        {
            // Ciphers are Transient so send and receive directions always receive distinct instances/keys.
            cipher
                .AddTransient<AesGcmCipher>("aes-256-gcm")
                .AddTransient<ChaCha20Poly1305Cipher>("chacha20-poly1305");

            keyMaterialDeriver
                .AddSingleton<HkdfKeyMaterialDeriver>("hkdf")
                .AddSingleton<ScryptKeyMaterialDeriver>("scrypt");

            authenticator.AddSingleton<NoneAuthenticator>("none");
            transport.AddSingleton<TcpTransport>("tcp");

            // Shared 0-RTT handshake infrastructure singletons for client and server hosts.
            services.TryAddSingleton<ServerZeroRttTicketManager>();
            services.TryAddSingleton<ZeroRttReplayGuard>();
            services.TryAddSingleton<ClientZeroRttSessionCache>();
        }
    }
}
