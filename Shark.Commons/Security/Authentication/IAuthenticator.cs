using System;

namespace Shark.Security.Authentication
{
    /// <summary>
    /// Supplies authentication key material for the Shark v9 mutual ECDH + HKDF handshake.
    /// Implementations are registered as singletons and must be thread-safe.
    /// </summary>
    public interface IAuthenticator
    {
        /// <summary>
        /// Gets the canonical name of this authenticator (for example, <c>"none"</c> or <c>"simple"</c>).
        /// </summary>
        string Name { get; }

        /// <summary>
        /// Gets a value indicating whether this authenticator enforces peer identity verification
        /// via a shared secret (<c>true</c>) or runs in opportunistic forward-secret mode (<c>false</c>).
        /// </summary>
        bool RequiresAuthentication { get; }

        /// <summary>
        /// Returns the pre-shared key material mixed into the Shark v9 handshake key schedule.
        /// Expensive password derivations should be computed and cached once at initialization time.
        /// </summary>
        ReadOnlyMemory<byte> GetPreSharedKey();
    }
}
