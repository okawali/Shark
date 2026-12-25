using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shark.Constants;
using Shark.DependencyInjection.Extensions;
using Shark.Net.Transport;
using Shark.Options;
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Server.Net.Internal
{
    internal sealed class DefaultSharkServer : SharkServer, IAsyncDisposable
    {
        private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ITransportListener? _listener;
        private string _transportName = SharkDefaults.DefaultTransportName;
        private int _listenerDisposed;

        public override ILogger Logger { get; }
        public override IServiceProvider ServiceProvider { get; }
        internal EndPoint? LocalEndPoint => _listener?.LocalEndPoint;
        internal Task ReadyTask => _readyTcs.Task;
        internal string TransportName => _transportName;

        public DefaultSharkServer(
            IServiceProvider serviceProvider,
            ILogger<DefaultSharkServer> logger,
            IOptions<BindingOptions> bindingOptions)
            : base(bindingOptions?.Value)
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(bindingOptions);

            ServiceProvider = serviceProvider;
            Logger = logger;
        }

        public override async Task Start(CancellationToken token)
        {
            BindingOptions.Validate();

            ITransport transport;
            ITransportListener listener;
            try
            {
                using (var resolveScope = ServiceProvider.CreateScope())
                {
                    transport = resolveScope.ServiceProvider.GetByName<ITransport>(BindingOptions.Transport);
                }

                _transportName = transport.Name;
                listener = await transport.ListenAsync(BindingOptions, token).ConfigureAwait(false);
                _listener = listener;
                _readyTcs.TrySetResult();
            }
            catch (Exception ex)
            {
                _readyTcs.TrySetException(ex);
                throw;
            }

            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    "Shark server started (transport={Transport}, nativeMux={NativeMux}), listening on {Endpoint}, backlog: {Backlog}, maxConnections: {MaxConnections}",
                    transport.Name,
                    transport.SupportsNativeStreamMultiplexing,
                    listener.LocalEndPoint,
                    BindingOptions.Backlog,
                    BindingOptions.MaxConnections);
            }

            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool acquiredSlot = false;
                    ITransportConnection? connection = null;
                    IServiceScope? scope = null;
                    SharkClient? sharkClient = null;

                    try
                    {
                        acquiredSlot = await AcquireConnectionSlotAsync(token).ConfigureAwait(false);
                        connection = await listener.AcceptAsync(token).ConfigureAwait(false);

                        scope = ServiceProvider.CreateScope();
                        sharkClient = connection.SupportsNativeStreamMultiplexing
                            ? ActivatorUtilities.CreateInstance<MuxSharkClient>(
                                scope.ServiceProvider,
                                connection,
                                transport.Name,
                                this,
                                BindingOptions,
                                token)
                            : ActivatorUtilities.CreateInstance<DefaultSharkClient>(
                                scope.ServiceProvider,
                                connection,
                                transport.Name,
                                this,
                                BindingOptions,
                                token);

                        OnClientConnect(sharkClient, scope, holdsConnectionSlot: acquiredSlot);

                        acquiredSlot = false;
                        connection = null;
                        scope = null;
                        sharkClient = null;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        await CleanupUnregisteredAcceptAsync(sharkClient, scope, connection, acquiredSlot)
                            .ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Failed to initialize an accepted shark client (transport={Transport})", transport.Name);
                        await CleanupUnregisteredAcceptAsync(sharkClient, scope, connection, acquiredSlot)
                            .ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                await DisposeListenerAsync().ConfigureAwait(false);
            }
        }

        private async ValueTask CleanupUnregisteredAcceptAsync(
            SharkClient? sharkClient,
            IServiceScope? scope,
            ITransportConnection? connection,
            bool acquiredSlot)
        {
            if (sharkClient is not null)
            {
                try
                {
                    await sharkClient.CloseTransportAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                sharkClient.Dispose();
            }
            else if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            scope?.Dispose();
            if (acquiredSlot)
            {
                ReleaseConnectionSlot();
            }
        }

        private async ValueTask DisposeListenerAsync()
        {
            if (Interlocked.Exchange(ref _listenerDisposed, 1) != 0)
            {
                return;
            }

            var listener = _listener;
            if (listener is not null)
            {
                try
                {
                    await listener.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Failed to dispose transport listener");
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _listenerDisposed, 1) == 0)
            {
                var listener = _listener;
                if (listener is not null)
                {
                    try
                    {
                        listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Failed to synchronously dispose transport listener");
                    }
                }
            }

            base.Dispose(disposing);
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeListenerAsync().ConfigureAwait(false);
            base.Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}
