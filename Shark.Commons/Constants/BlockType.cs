namespace Shark.Constants
{
    public static class BlockType
    {
        // Shark v9 mutual ECDH + HKDF handshake blocks (pre-authentication)
        public const byte CLIENT_HELLO = 0x01;
        public const byte SERVER_HELLO = 0x02;
        public const byte CLIENT_FINISH = 0x03;

        // Authenticated tunnel control & stream data blocks
        public const byte CONNECT = 0x04;
        public const byte CONNECTED = 0x05;
        public const byte DATA = 0x06;
        public const byte DISCONNECT = 0x07;
        public const byte PING = 0x08;
        public const byte HALF_CLOSE = 0x09;

        public const byte CONNECT_FAILED = 0xF0;
        public const byte INVALID = 0xFF;
    }
}
