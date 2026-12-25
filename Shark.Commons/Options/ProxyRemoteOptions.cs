using Microsoft.Extensions.Options;
using Shark.Constants;
using Shark.Data;
using System.Collections.Generic;

namespace Shark.Options
{
    public class ProxyRemoteOptions
    {
        public ServerEndpoint Remote { set; get; } = new() { Address = "127.0.0.1", Port = 12306 };

        /// <summary>
        /// Maximum pooled tunnel connections to the Shark server (<c>0</c> = unlimited).
        /// </summary>
        public int MaxClientCount { set; get; }

        /// <summary>
        /// Registered transport plugin name (default <c>"tcp"</c>; e.g. <c>"quic"</c> when <c>Shark.Quic</c> is installed).
        /// </summary>
        public string Transport { set; get; } = SharkDefaults.DefaultTransportName;

        /// <summary>
        /// Optional TLS Server Name Indication (SNI) override for TLS-backed transport plugins.
        /// Defaults to <see cref="Remote"/>'s address when omitted.
        /// </summary>
        public string? ServerName { set; get; }

        /// <summary>
        /// Optional pinned SHA-256 hex thumbprint of the server's TLS certificate.
        /// </summary>
        public string? ServerCertificateSha256 { set; get; }

        /// <summary>
        /// Allows self-signed TLS server certificates (default <c>true</c>), relying on Shark v9
        /// channel-bound ECDH + HKDF + PSK mutual authentication on the control stream to defeat MITM.
        /// Set to <c>false</c> to require standard OS CA chain validation unless <see cref="ServerCertificateSha256"/> is set.
        /// </summary>
        public bool AllowSelfSignedServerCertificate { set; get; } = true;

        /// <summary>
        /// Maximum idle/operation wait time in seconds.
        /// </summary>
        public int MaxWaitTimeSeconds { set; get; } = SharkDefaults.DefaultMaxWaitTime / 1000;

        /// <summary>
        /// Maximum pre-authentication handshake timeout in seconds.
        /// </summary>
        public int HandshakeTimeoutSeconds { set; get; } = SharkDefaults.DefaultHandshakeTimeout / 1000;

        public ValidateOptionsResult ValidateResult()
        {
            var errors = new List<string>();

            if (Remote is null)
            {
                errors.Add("ProxyRemoteOptions.Remote must not be null.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(Remote.Address))
                {
                    errors.Add("ProxyRemoteOptions.Remote.Address must not be empty.");
                }

                if (Remote.Port == 0)
                {
                    errors.Add("ProxyRemoteOptions.Remote.Port must be greater than 0.");
                }
            }

            if (MaxClientCount < 0)
            {
                errors.Add($"ProxyRemoteOptions.MaxClientCount must be >= 0 (got {MaxClientCount}).");
            }

            if (MaxWaitTimeSeconds <= 0)
            {
                errors.Add($"ProxyRemoteOptions.MaxWaitTimeSeconds must be positive (got {MaxWaitTimeSeconds}).");
            }

            if (HandshakeTimeoutSeconds <= 0)
            {
                errors.Add($"ProxyRemoteOptions.HandshakeTimeoutSeconds must be positive (got {HandshakeTimeoutSeconds}).");
            }

            if (!string.IsNullOrWhiteSpace(ServerCertificateSha256)
                && !OptionsValidationHelper.TryParseSha256Thumbprint(ServerCertificateSha256, out _))
            {
                errors.Add("ProxyRemoteOptions.ServerCertificateSha256 must be a valid 64-character hexadecimal SHA-256 thumbprint.");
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
                throw new OptionsValidationException(nameof(ProxyRemoteOptions), typeof(ProxyRemoteOptions), result.Failures);
            }
        }
    }

    public sealed class ProxyRemoteOptionsValidator : IValidateOptions<ProxyRemoteOptions>
    {
        public ValidateOptionsResult Validate(string? name, ProxyRemoteOptions options)
        {
            return options is null
                ? ValidateOptionsResult.Fail("ProxyRemoteOptions must not be null.")
                : options.ValidateResult();
        }
    }
}
