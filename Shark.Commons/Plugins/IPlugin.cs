using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.DependencyInjection;
using Shark.Net.Transport;
using Shark.Security.Authentication;
using Shark.Security.Crypto;

namespace Shark.Plugins
{
    public interface IPlugin
    {
        void Configure(
            IServiceCollection services,
            IConfiguration configuration,
            NamedServiceFactoryBuilder<ISymmetricCipher> cipher,
            NamedServiceFactoryBuilder<IKeyMaterialDeriver> keyMaterialDeriver,
            NamedServiceFactoryBuilder<IAuthenticator> authenticator,
            NamedServiceFactoryBuilder<ITransport> transport);
    }
}
