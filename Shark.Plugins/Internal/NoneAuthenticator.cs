using Shark.Security.Authentication;
using System;

namespace Shark.Plugins.Internal
{
    public sealed class NoneAuthenticator : IAuthenticator
    {
        public string Name => "none";
        public bool RequiresAuthentication => false;
        public ReadOnlyMemory<byte> GetPreSharedKey() => ReadOnlyMemory<byte>.Empty;
    }
}
