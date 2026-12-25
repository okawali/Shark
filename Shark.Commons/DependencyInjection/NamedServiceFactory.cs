using System;
using System.Collections.Generic;

namespace Shark.DependencyInjection
{
    internal sealed class NamedServiceFactory<TService> : INamedServiceFactory<TService>
        where TService : class
    {
        private readonly IServiceProvider _services;
        private readonly Dictionary<string, Type> _registrations;
        private readonly string _fallback;

        public string FallbackName => _fallback;
        public IReadOnlyCollection<string> RegisteredNames => _registrations.Keys;

        internal NamedServiceFactory(
            IServiceProvider services,
            Dictionary<string, Type> registrations,
            string fallback)
        {
            _services = services;
            _registrations = registrations;
            _fallback = fallback ?? string.Empty;
        }

        public TService GetService(string? name)
        {
            var resolvedName = string.IsNullOrWhiteSpace(name)
                ? _fallback
                : name.Trim();

            if (string.IsNullOrWhiteSpace(resolvedName) || !_registrations.TryGetValue(resolvedName, out var type))
            {
                throw new InvalidOperationException(
                    $"Service '{resolvedName}' for {typeof(TService).Name} is not registered. Available: {string.Join(", ", _registrations.Keys)}");
            }

            if (_services.GetService(type) is not TService service)
            {
                throw new InvalidOperationException(
                    $"Registered service '{resolvedName}' ({type.FullName}) for {typeof(TService).Name} could not be resolved.");
            }

            return service;
        }
    }
}
