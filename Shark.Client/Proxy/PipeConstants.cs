using System.IO.Pipelines;

namespace Shark.Client.Proxy
{
    internal static class PipeConstants
    {
        public const int CopyBufferSize = 64 * 1024;
        public const int MaxHttpHeaderBytes = 32 * 1024;
        // Fits maximum 65,535-byte UDP payload + maximum 262-byte SOCKS5 UDP relay header + margin.
        public const int UdpBufferSize = 66_048;

        public static PipeOptions DefaultPipeOptions => PipeOptions.Default;
    }
}
