using System;

namespace Shark
{
    public class SharkException : Exception
    {
        public SharkException() { }
        public SharkException(string? message) : base(message) { }
        public SharkException(string? message, Exception? inner) : base(message, inner) { }
    }
}
