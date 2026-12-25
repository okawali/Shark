using System.Collections.Generic;

namespace Shark.DependencyInjection
{
    public interface INamedServiceFactory<TService>
        where TService : class
    {
        string FallbackName { get; }
        IReadOnlyCollection<string> RegisteredNames { get; }
        TService GetService(string? name);
    }
}
