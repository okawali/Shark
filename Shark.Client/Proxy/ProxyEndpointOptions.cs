using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Shark.Client.Proxy
{
    public readonly record struct BoundProxyEndpoint(IPEndPoint EndPoint, ProxyProtocol Protocol);

    public sealed class ProxyEndpointRegistration
    {
        public IPEndPoint EndPoint { get; init; } = new(IPAddress.Loopback, 1080);
        public ProxyProtocol Protocol { get; init; } = ProxyProtocol.Socks5;
    }

    public sealed class ProxyEndpointsOptions
    {
        public List<ProxyEndpointRegistration> Endpoints { get; set; } = [];

        public ValidateOptionsResult ValidateResult()
        {
            var errors = new List<string>();

            if (Endpoints is null || Endpoints.Count == 0)
            {
                errors.Add("At least one client proxy endpoint must be configured.");
                return ValidateOptionsResult.Fail(errors);
            }

            for (int i = 0; i < Endpoints.Count; i++)
            {
                var entry = Endpoints[i];
                if (entry is null)
                {
                    errors.Add($"Proxy endpoint at index {i} must not be null.");
                    continue;
                }

                if (entry.EndPoint is null)
                {
                    errors.Add($"Proxy endpoint at index {i} must specify a valid EndPoint.");
                    continue;
                }

                if (entry.EndPoint.Port < IPEndPoint.MinPort || entry.EndPoint.Port > IPEndPoint.MaxPort)
                {
                    errors.Add($"Proxy endpoint at index {i} has an out-of-range port {entry.EndPoint.Port}.");
                }

                if (!Enum.IsDefined(entry.Protocol))
                {
                    errors.Add($"Proxy endpoint at index {i} specifies an unsupported protocol '{entry.Protocol}'.");
                }
            }

            if (errors.Count > 0)
            {
                return ValidateOptionsResult.Fail(errors);
            }

            for (int i = 0; i < Endpoints.Count; i++)
            {
                var a = Endpoints[i];
                if (a.EndPoint.Port == 0)
                {
                    continue;
                }

                IPAddress ipA = NormalizeAddress(a.EndPoint.Address);
                for (int j = i + 1; j < Endpoints.Count; j++)
                {
                    var b = Endpoints[j];
                    if (b.EndPoint.Port != a.EndPoint.Port)
                    {
                        continue;
                    }

                    IPAddress ipB = NormalizeAddress(b.EndPoint.Address);
                    if (AddressesOverlap(ipA, ipB))
                    {
                        errors.Add(
                            $"Duplicate or overlapping proxy endpoint bindings on port {a.EndPoint.Port}: " +
                            $"'{a.EndPoint}' ({a.Protocol}) conflicts with '{b.EndPoint}' ({b.Protocol}).");
                    }
                }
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
                throw new InvalidOperationException(string.Join(" ", result.Failures));
            }
        }

        private static IPAddress NormalizeAddress(IPAddress address)
        {
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }

        private static bool AddressesOverlap(IPAddress a, IPAddress b)
        {
            if (a.Equals(b))
            {
                return true;
            }

            // Dual-mode [::] listens on all IPv4 and IPv6 interfaces on the same port.
            if (a.Equals(IPAddress.IPv6Any) || b.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            // 0.0.0.0 overlaps any IPv4 address on the same port.
            if (a.Equals(IPAddress.Any) && b.AddressFamily == AddressFamily.InterNetwork)
            {
                return true;
            }

            if (b.Equals(IPAddress.Any) && a.AddressFamily == AddressFamily.InterNetwork)
            {
                return true;
            }

            return false;
        }
    }

    public sealed class ProxyEndpointsOptionsValidator : IValidateOptions<ProxyEndpointsOptions>
    {
        public ValidateOptionsResult Validate(string? name, ProxyEndpointsOptions options)
        {
            return options is null
                ? ValidateOptionsResult.Fail("ProxyEndpointsOptions must not be null.")
                : options.ValidateResult();
        }
    }
}
