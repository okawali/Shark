using System;

namespace Shark.Data
{
    /// <summary>
    /// Represents an upstream Shark server endpoint (host/IP and port) decoupled from
    /// proxied target transport semantics (<see cref="RemoteType"/>).
    /// </summary>
    public sealed class ServerEndpoint : IEquatable<ServerEndpoint>
    {
        public string Address { get; set; } = string.Empty;
        public ushort Port { get; set; }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Address))
            {
                throw new SharkException("Server endpoint address must not be empty.");
            }

            if (Port == 0)
            {
                throw new SharkException("Server endpoint port must be greater than 0.");
            }
        }

        public override string ToString()
        {
            string address = Address?.Trim() ?? string.Empty;
            string formattedHost = address.Contains(':') && !address.StartsWith('[')
                ? $"[{address}]"
                : address;
            return $"{formattedHost}:{Port}";
        }

        public string ToString(string? transportName)
        {
            string endpoint = ToString();
            return string.IsNullOrWhiteSpace(transportName)
                ? endpoint
                : $"{endpoint}/{transportName.Trim()}";
        }

        public bool Equals(ServerEndpoint? other)
        {
            if (other is null)
            {
                return false;
            }

            if (ReferenceEquals(this, other))
            {
                return true;
            }

            return Port == other.Port
                && string.Equals(Address?.Trim(), other.Address?.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object? obj) => obj is ServerEndpoint other && Equals(other);

        public override int GetHashCode()
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Address?.Trim() ?? string.Empty),
                Port);
        }
    }
}
