using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shark.Options;
using Shark.Security.Crypto;
using System;

namespace Shark.DependencyInjection.Extensions
{
    public static class ServiceProviderExtensions
    {
        public static TService GetByName<TService>(this IServiceProvider services, string? name)
            where TService : class
        {
            ArgumentNullException.ThrowIfNull(services);
            var factory = services.GetRequiredService<INamedServiceFactory<TService>>();
            return factory.GetService(name);
        }

        public static TService GetByConfiguration<TService>(this IServiceProvider services)
            where TService : class
        {
            ArgumentNullException.ThrowIfNull(services);
            var option = services.GetService<IOptions<GenericOptions<TService>>>();
            return GetByName<TService>(services, option?.Value?.Name);
        }

        /// <summary>
        /// Resolves the effective service name configured in <see cref="GenericOptions{TService}"/>,
        /// falling back to the factory's default name only when the configured value is null or whitespace.
        /// </summary>
        public static string GetConfiguredName<TService>(this IServiceProvider services)
            where TService : class
        {
            ArgumentNullException.ThrowIfNull(services);
            var factory = services.GetRequiredService<INamedServiceFactory<TService>>();
            var configured = services.GetService<IOptions<GenericOptions<TService>>>()?.Value?.Name;
            return string.IsNullOrWhiteSpace(configured) ? factory.FallbackName : configured.Trim();
        }

        /// <summary>
        /// Resolves two distinct <see cref="ISymmetricCipher"/> instances for independent send and receive directions.
        /// </summary>
        public static (ISymmetricCipher SendCipher, ISymmetricCipher ReceiveCipher) CreateCipherPair(
            this IServiceProvider services,
            string? cipherName = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var factory = services.GetRequiredService<INamedServiceFactory<ISymmetricCipher>>();
            var resolvedName = string.IsNullOrWhiteSpace(cipherName)
                ? services.GetService<IOptions<GenericOptions<ISymmetricCipher>>>()?.Value?.Name
                : cipherName;

            var sendCipher = factory.GetService(resolvedName);
            var receiveCipher = factory.GetService(resolvedName);

            if (ReferenceEquals(sendCipher, receiveCipher))
            {
                throw new InvalidOperationException(
                    $"Cipher '{sendCipher.Name}' must be registered as Transient so send and receive directions receive distinct instances.");
            }

            return (sendCipher, receiveCipher);
        }
    }
}
