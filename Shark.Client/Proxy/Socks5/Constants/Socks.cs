using Shark.Constants;

namespace Shark.Client.Proxy.Socks5.Constants
{
    public class Socks
    {
        public const byte VERSION = 0x05;
    }

    public static class SocksAuthType
    {
        public const byte NO_AUTH = 0x00;
        // Unsupported
        public const byte GSSAPI = 0x01;
        public const byte PASSWORD = 0x02;
        public const byte UNAVAILABLE = 0xFF;
    }

    public static class SocksCommand
    {
        public const byte CONNECT = 0x01;
        // Unsupported
        public const byte BIND = 0x02;
        public const byte UDP = 0x03;
    }

    public static class SocksAddressType
    {
        public const byte IPV4 = 0x01;
        public const byte DOMAIN = 0x03;
        public const byte IPV6 = 0x04;
    }

    /// <summary>
    /// RFC 1928 §6 SOCKS5 reply field (<c>REP</c>) status codes.
    /// </summary>
    public static class SocksResponse
    {
        public const byte SUCCESS = 0x00;
        public const byte GENERAL_FAILURE = 0x01;
        public const byte SOCKS_FAILED = 0x01;
        public const byte CONNECTION_NOT_ALLOWED = 0x02;
        public const byte CANNOT_CONNECT = 0x02;
        public const byte NETWORK_UNREACHABLE = 0x03;
        public const byte INTERNET_NOT_REACHED = 0x03;
        public const byte HOST_UNREACHABLE = 0x04;
        public const byte HOST_NOT_REACHED = 0x04;
        public const byte CONNECTION_REFUSED = 0x05;
        public const byte TTL_EXPIRED = 0x06;
        public const byte COMMAND_NOT_SUPPORTED = 0x07;
        public const byte ADDRESS_TYPE_NOT_SUPPORTED = 0x08;

        public static byte FromMuxStatus(MuxConnectStatus status) => status switch
        {
            MuxConnectStatus.Connected => SUCCESS,
            MuxConnectStatus.GeneralFailure => GENERAL_FAILURE,
            MuxConnectStatus.NetworkUnreachable => NETWORK_UNREACHABLE,
            MuxConnectStatus.HostUnreachable => HOST_UNREACHABLE,
            MuxConnectStatus.ConnectionRefused => CONNECTION_REFUSED,
            MuxConnectStatus.TimedOut => TTL_EXPIRED,
            _ => GENERAL_FAILURE
        };
    }
}
