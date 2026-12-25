namespace Shark.Constants
{
    /// <summary>
    /// Application error codes for Shark v9 native-multiplexed transports (for example, QUIC).
    /// </summary>
    public static class MuxErrorCodes
    {
        // Connection close error codes
        public const long NoError = 0x00;
        public const long AuthFailed = 0x01;
        public const long ProtocolError = 0x02;
        public const long ServerShutdown = 0x03;

        // Per-stream abort error codes
        public const long StreamCancelled = 0x10;
        public const long ConnectFailed = 0x11;
        public const long InvalidStreamHeader = 0x12;
        public const long UdpOversizedOrInvalid = 0x13;
    }

    /// <summary>
    /// RFC 1928-aligned connect status codes returned on Shark v9 native-multiplexed proxy streams.
    /// </summary>
    public enum MuxConnectStatus : byte
    {
        Connected = 0x00,
        GeneralFailure = 0x01,
        NetworkUnreachable = 0x03,
        HostUnreachable = 0x04,
        ConnectionRefused = 0x05,
        TimedOut = 0x06
    }
}
