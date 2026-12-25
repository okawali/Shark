using System;

namespace Shark.Security.Authentication
{
    public class AuthenticationException : Exception
    {
        public AuthenticationException() { }
        public AuthenticationException(string? message) : base(message) { }
        public AuthenticationException(string? message, Exception? inner) : base(message, inner) { }
    }
}
