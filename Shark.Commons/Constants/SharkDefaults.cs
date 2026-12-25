using System;

namespace Shark.Constants
{
    public static class SharkDefaults
    {
        public const ushort ProtocolMagic = 0x534B; // 'S', 'K'
        public const ushort MuxStreamMagic = 0x5351; // 'S', 'Q'
        public const byte ProtocolVersion = 9;
        public const string QuicAlpn = "shark-v9";

        public const string DefaultTransportName = "tcp";
        public const string DefaultCipherName = "aes-256-gcm";
        public const string DefaultKeyDeriverName = "hkdf";
        public const string DefaultAuthenticatorName = "none";

        public const int PreAuthMaximumBlockLength = 4_096;
        public const int MaxDataFramePayloadLength = 65_536;
        public const int MaximumBlockLength = 131_072; // Fits 64 KB UDP datagram + framing + AEAD tag
        public const int MaxUdpDatagramLength = 65_535;

        public const int DefaultConnectTimeout = 15_000;
        public const int DefaultHandshakeTimeout = 10_000;
        public const int DefaultMaxWaitTime = 60_000;

        public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(DefaultConnectTimeout);
        public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromMilliseconds(DefaultHandshakeTimeout);
        public static readonly TimeSpan MaxWaitTime = TimeSpan.FromMilliseconds(DefaultMaxWaitTime);

        public const int DefaultBacklog = 512;
        public const int DefaultMaxConnections = 1_024;
    }
}
