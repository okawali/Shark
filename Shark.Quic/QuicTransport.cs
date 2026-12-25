using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Shark.Constants;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Security;
using Shark.Utils;
using System;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Shark.Quic
{
    /// <summary>
    /// Standalone QUIC (RFC 9000 / <see cref="System.Net.Quic"/>) transport plugin for Shark v9.
    /// Exposes native per-flow bidirectional stream multiplexing with zero-config ephemeral TLS 1.3
    /// certificates and SHA-256 certificate channel binding into the Shark v9 mutual handshake.
    /// </summary>
    public sealed class QuicTransport : ITransport
    {
        private const int ServerMaxInboundBidirectionalStreams = 1024;
        private const int ClientMaxInboundBidirectionalStreams = 4;
        private const int ConnectionReceiveWindow = 16 * 1024 * 1024;
        private const int StreamReceiveWindow = 1024 * 1024;

        private const string UnsupportedQuicMessage =
            "QUIC transport requires the native MsQuic library (msquic.dll / libmsquic), which is not installed or supported on this OS. " +
            "Install 'libmsquic' from packages.microsoft.com on Linux or switch transport to 'tcp'.";

        private readonly IConfiguration? _configuration;
        private readonly ILogger<QuicTransport>? _logger;

        public string Name => "quic";
        public bool SupportsNativeStreamMultiplexing => true;

        public QuicTransport(IConfiguration? configuration = null, ILogger<QuicTransport>? logger = null)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public ValueTask<ITransportConnection> ConnectAsync(
            ProxyRemoteOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return ConnectSupportedAsync(options, cancellationToken);
            }

            throw new SharkException(UnsupportedQuicMessage);
        }

        public ValueTask<ITransportListener> ListenAsync(
            BindingOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return ListenSupportedAsync(options, cancellationToken);
            }

            throw new SharkException(UnsupportedQuicMessage);
        }

        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private async ValueTask<ITransportConnection> ConnectSupportedAsync(
            ProxyRemoteOptions options,
            CancellationToken cancellationToken)
        {
            if (!QuicConnection.IsSupported)
            {
                throw new SharkException(UnsupportedQuicMessage);
            }

            string alpn = ResolveAlpn();
            string targetHost = !string.IsNullOrWhiteSpace(options.ServerName)
                ? options.ServerName.Trim()
                : !string.IsNullOrWhiteSpace(_configuration?["quic:serverName"])
                    ? _configuration!["quic:serverName"]!.Trim()
                    : !string.IsNullOrWhiteSpace(options.Remote.Address)
                        ? options.Remote.Address.Trim()
                        : "shark-quic";

            string? pinnedSha256 = !string.IsNullOrWhiteSpace(options.ServerCertificateSha256)
                ? options.ServerCertificateSha256
                : _configuration?["quic:serverCertSha256"];

            bool allowSelfSigned = ResolveAllowSelfSigned(options);

            EndPoint remoteEndPoint = IPAddress.TryParse(options.Remote.Address, out var ip)
                ? new IPEndPoint(ip, options.Remote.Port)
                : new DnsEndPoint(options.Remote.Address, options.Remote.Port);

            int maxWaitSeconds = options.MaxWaitTimeSeconds;
            var clientOptions = new QuicClientConnectionOptions
            {
                RemoteEndPoint = remoteEndPoint,
                DefaultCloseErrorCode = MuxErrorCodes.NoError,
                DefaultStreamErrorCode = MuxErrorCodes.StreamCancelled,
                HandshakeTimeout = TimeSpan.FromSeconds(options.HandshakeTimeoutSeconds),
                IdleTimeout = TimeSpan.FromSeconds(maxWaitSeconds),
                KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(maxWaitSeconds / 3, 5, 20)),
                MaxInboundBidirectionalStreams = ClientMaxInboundBidirectionalStreams,
                MaxInboundUnidirectionalStreams = 0,
                InitialReceiveWindowSizes = new QuicReceiveWindowSizes
                {
                    Connection = ConnectionReceiveWindow,
                    LocallyInitiatedBidirectionalStream = StreamReceiveWindow,
                    RemotelyInitiatedBidirectionalStream = StreamReceiveWindow,
                    UnidirectionalStream = 64 * 1024
                },
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = [new SslApplicationProtocol(alpn)],
                    TargetHost = targetHost,
                    RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                        TlsCertificateUtils.ValidateServerCertificate(certificate, sslPolicyErrors, pinnedSha256, allowSelfSigned)
                }
            };

            var connection = await QuicConnection.ConnectAsync(clientOptions, cancellationToken).ConfigureAwait(false);
            try
            {
                var remoteCert = connection.RemoteCertificate
                    ?? throw new SharkException("QUIC server did not present a TLS certificate.");

                byte[] channelBinding = TlsCertificateUtils.GetCertificateSha256(remoteCert);
                return new QuicTransportConnection(connection, channelBinding);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private async ValueTask<ITransportListener> ListenSupportedAsync(
            BindingOptions options,
            CancellationToken cancellationToken)
        {
            if (!QuicListener.IsSupported)
            {
                throw new SharkException(UnsupportedQuicMessage);
            }

            string alpn = ResolveAlpn();
            string? rawCertPath = !string.IsNullOrWhiteSpace(options.CertificatePath)
                ? options.CertificatePath
                : _configuration?["quic:certPath"];
            string? certPath = string.IsNullOrWhiteSpace(rawCertPath)
                ? null
                : PathUtils.ResolvePath(rawCertPath, _configuration);

            string? rawKeyPath = !string.IsNullOrWhiteSpace(options.CertificateKeyPath)
                ? options.CertificateKeyPath
                : _configuration?["quic:keyPath"];
            string? keyPath = string.IsNullOrWhiteSpace(rawKeyPath)
                ? null
                : PathUtils.ResolvePath(rawKeyPath, _configuration);

            string? certPassword = !string.IsNullOrEmpty(options.CertificatePassword)
                ? options.CertificatePassword
                : _configuration?["quic:certPassword"];

            var serverCertificate = TlsCertificateUtils.LoadServerCertificate(certPath, certPassword, keyPath);
            try
            {
                byte[] certSha256 = TlsCertificateUtils.GetCertificateSha256(serverCertificate);
                int maxWaitSeconds = options.MaxWaitTimeSeconds;
                var alpnList = new[] { new SslApplicationProtocol(alpn) };

                var listenerOptions = new QuicListenerOptions
                {
                    ListenEndPoint = options.EndPoint,
                    ListenBacklog = options.Backlog,
                    ApplicationProtocols = [new SslApplicationProtocol(alpn)],
                    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                    {
                        DefaultCloseErrorCode = MuxErrorCodes.NoError,
                        DefaultStreamErrorCode = MuxErrorCodes.StreamCancelled,
                        HandshakeTimeout = TimeSpan.FromSeconds(options.HandshakeTimeoutSeconds),
                        IdleTimeout = TimeSpan.FromSeconds(maxWaitSeconds),
                        KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(maxWaitSeconds / 3, 5, 20)),
                        MaxInboundBidirectionalStreams = ServerMaxInboundBidirectionalStreams,
                        MaxInboundUnidirectionalStreams = 0,
                        InitialReceiveWindowSizes = new QuicReceiveWindowSizes
                        {
                            Connection = ConnectionReceiveWindow,
                            LocallyInitiatedBidirectionalStream = StreamReceiveWindow,
                            RemotelyInitiatedBidirectionalStream = StreamReceiveWindow,
                            UnidirectionalStream = 64 * 1024
                        },
                        ServerAuthenticationOptions = new SslServerAuthenticationOptions
                        {
                            ApplicationProtocols = [.. alpnList],
                            ServerCertificate = serverCertificate,
                            ClientCertificateRequired = false
                        }
                    })
                };

                var listener = await QuicListener.ListenAsync(listenerOptions, cancellationToken).ConfigureAwait(false);
                _logger?.LogInformation(
                    "QUIC listener started on {Endpoint} (ALPN={Alpn}, CertSHA256={Thumbprint})",
                    listener.LocalEndPoint,
                    alpn,
                    Convert.ToHexString(certSha256));

                return new QuicTransportListener(listener, serverCertificate, certSha256);
            }
            catch
            {
                serverCertificate.Dispose();
                throw;
            }
        }

        private string ResolveAlpn()
        {
            var configured = _configuration?["quic:alpn"];
            return string.IsNullOrWhiteSpace(configured) ? SharkDefaults.QuicAlpn : configured.Trim();
        }

        private bool ResolveAllowSelfSigned(ProxyRemoteOptions options)
        {
            if (!options.AllowSelfSignedServerCertificate)
            {
                return false;
            }

            if (bool.TryParse(_configuration?["quic:allowSelfSignedCert"], out bool configured))
            {
                return configured;
            }

            return true;
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    internal sealed class QuicTransportListener : ITransportListener
    {
        private readonly QuicListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly byte[] _certSha256;
        private int _disposed;

        public EndPoint LocalEndPoint { get; }

        public QuicTransportListener(QuicListener listener, X509Certificate2 certificate, byte[] certSha256)
        {
            _listener = listener;
            _certificate = certificate;
            _certSha256 = certSha256;
            LocalEndPoint = listener.LocalEndPoint;
        }

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var connection = await _listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);
            return new QuicTransportConnection(connection, _certSha256);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    await _listener.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    _certificate.Dispose();
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    internal sealed class QuicTransportConnection : ITransportConnection
    {
        private readonly QuicConnection _connection;
        private readonly byte[] _channelBinding;
        private int _closed;

        public EndPoint? RemoteEndPoint { get; }
        public EndPoint? LocalEndPoint { get; }
        public bool SupportsNativeStreamMultiplexing => true;
        public ReadOnlyMemory<byte> ChannelBinding => _channelBinding;

        public QuicTransportConnection(QuicConnection connection, byte[] channelBinding)
        {
            _connection = connection;
            _channelBinding = channelBinding;
            RemoteEndPoint = connection.RemoteEndPoint;
            LocalEndPoint = connection.LocalEndPoint;
        }

        public async ValueTask<ITransportStream> OpenStreamAsync(CancellationToken cancellationToken = default)
        {
            var stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken)
                .ConfigureAwait(false);
            return new QuicTransportStream(stream);
        }

        public async ValueTask<ITransportStream> AcceptStreamAsync(CancellationToken cancellationToken = default)
        {
            var stream = await _connection.AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);
            if (stream.Type != QuicStreamType.Bidirectional)
            {
                stream.Abort(QuicAbortDirection.Both, MuxErrorCodes.ProtocolError);
                await stream.DisposeAsync().ConfigureAwait(false);
                throw new SharkException("Expected a bidirectional QUIC stream.");
            }

            return new QuicTransportStream(stream);
        }

        public async ValueTask CloseAsync(long errorCode = 0, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    await _connection.CloseAsync(errorCode, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await CloseAsync(MuxErrorCodes.NoError).ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    internal sealed class QuicTransportStream : ITransportStream
    {
        private readonly QuicStream _stream;
        private int _disposed;

        public QuicTransportStream(QuicStream stream)
        {
            _stream = stream;
        }

        public Stream AsStream() => _stream;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.ReadAsync(buffer, cancellationToken);

        public ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.ReadExactlyAsync(buffer, cancellationToken);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _stream.WriteAsync(buffer, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
            => new(_stream.FlushAsync(cancellationToken));

        public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                _stream.CompleteWrites();
            }
            catch
            {
            }

            return ValueTask.CompletedTask;
        }

        public void Abort()
        {
            try
            {
                _stream.Abort(QuicAbortDirection.Both, MuxErrorCodes.StreamCancelled);
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
