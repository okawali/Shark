using Shark.Options;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Net.Transport
{
    /// <summary>
    /// Pluggable tunnel transport abstraction registered via <see cref="Shark.DependencyInjection.INamedServiceFactory{ITransport}"/>.
    /// Implementations are registered as singletons and must be thread-safe.
    /// </summary>
    public interface ITransport
    {
        string Name { get; }
        bool SupportsNativeStreamMultiplexing { get; }
        ValueTask<ITransportConnection> ConnectAsync(ProxyRemoteOptions options, CancellationToken cancellationToken = default);
        ValueTask<ITransportListener> ListenAsync(BindingOptions options, CancellationToken cancellationToken = default);
    }
}
