using Microsoft.Extensions.Options;
using Shark.Constants;
using System.Collections.Generic;
using System.Net;

namespace Shark.Options
{
    public class BindingOptions
    {
        public IPEndPoint EndPoint { set; get; } = new(IPAddress.Loopback, 12306);
        public int Backlog { set; get; } = SharkDefaults.DefaultBacklog;

        /// <summary>
        /// Registered transport plugin name (default <c>"tcp"</c>; e.g. <c>"quic"</c> when <c>Shark.Quic</c> is installed).
        /// </summary>
        public string Transport { set; get; } = SharkDefaults.DefaultTransportName;

        /// <summary>
        /// Optional path to a server TLS certificate (.pfx/.p12 or .pem) for TLS-backed transport plugins.
        /// </summary>
        public string? CertificatePath { set; get; }

        /// <summary>
        /// Optional path to a separate PEM private key file when <see cref="CertificatePath"/> points to a PEM certificate.
        /// </summary>
        public string? CertificateKeyPath { set; get; }

        /// <summary>
        /// Optional password protecting <see cref="CertificatePath"/> (PKCS#12) or <see cref="CertificateKeyPath"/> (encrypted PEM).
        /// </summary>
        public string? CertificatePassword { set; get; }

        /// <summary>
        /// Maximum concurrent accepted tunnel connections (<c>0</c> = unlimited).
        /// </summary>
        public int MaxConnections { set; get; } = SharkDefaults.DefaultMaxConnections;

        /// <summary>
        /// Maximum idle/operation wait time in seconds.
        /// </summary>
        public int MaxWaitTimeSeconds { set; get; } = SharkDefaults.DefaultMaxWaitTime / 1000;

        /// <summary>
        /// Maximum pre-authentication handshake timeout in seconds.
        /// </summary>
        public int HandshakeTimeoutSeconds { set; get; } = SharkDefaults.DefaultHandshakeTimeout / 1000;

        /// <summary>
        /// Outbound target connect timeout in seconds.
        /// </summary>
        public int ConnectTimeoutSeconds { set; get; } = SharkDefaults.DefaultConnectTimeout / 1000;

        public ValidateOptionsResult ValidateResult()
        {
            var errors = new List<string>();

            if (EndPoint is null)
            {
                errors.Add("BindingOptions.EndPoint must not be null.");
            }
            else if (EndPoint.Port < IPEndPoint.MinPort || EndPoint.Port > IPEndPoint.MaxPort)
            {
                errors.Add($"BindingOptions.EndPoint.Port must be between {IPEndPoint.MinPort} and {IPEndPoint.MaxPort}.");
            }

            if (Backlog <= 0)
            {
                errors.Add($"BindingOptions.Backlog must be positive (got {Backlog}).");
            }

            if (MaxConnections < 0)
            {
                errors.Add($"BindingOptions.MaxConnections must be >= 0 (got {MaxConnections}).");
            }

            if (MaxWaitTimeSeconds <= 0)
            {
                errors.Add($"BindingOptions.MaxWaitTimeSeconds must be positive (got {MaxWaitTimeSeconds}).");
            }

            if (HandshakeTimeoutSeconds <= 0)
            {
                errors.Add($"BindingOptions.HandshakeTimeoutSeconds must be positive (got {HandshakeTimeoutSeconds}).");
            }

            if (ConnectTimeoutSeconds <= 0)
            {
                errors.Add($"BindingOptions.ConnectTimeoutSeconds must be positive (got {ConnectTimeoutSeconds}).");
            }

            if (!string.IsNullOrWhiteSpace(CertificateKeyPath) && string.IsNullOrWhiteSpace(CertificatePath))
            {
                errors.Add("BindingOptions.CertificateKeyPath cannot be specified without BindingOptions.CertificatePath.");
            }

            if (!string.IsNullOrWhiteSpace(CertificatePassword) && string.IsNullOrWhiteSpace(CertificatePath))
            {
                errors.Add("BindingOptions.CertificatePassword cannot be specified without BindingOptions.CertificatePath.");
            }

            return errors.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(errors);
        }

        public void Validate()
        {
            var result = ValidateResult();
            if (result.Failed)
            {
                throw new OptionsValidationException(nameof(BindingOptions), typeof(BindingOptions), result.Failures);
            }
        }
    }

    public sealed class BindingOptionsValidator : IValidateOptions<BindingOptions>
    {
        public ValidateOptionsResult Validate(string? name, BindingOptions options)
        {
            return options is null
                ? ValidateOptionsResult.Fail("BindingOptions must not be null.")
                : options.ValidateResult();
        }
    }
}
