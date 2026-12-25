using System;

namespace Shark.Client.Proxy.Socks5
{
    public class SocksException : Exception
    {
        public SocksException() { }
        public SocksException(string? message) : base(message) { }
        public SocksException(string? message, Exception? inner) : base(message, inner) { }
    }
}
