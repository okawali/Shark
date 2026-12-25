using System;

namespace Shark.Security.Handshake
{
    public sealed class SharkHandshakeResult : IDisposable
    {
        public int SessionId { get; }
        public string CipherName { get; }
        public string AuthenticatorName { get; }
        public TunnelSessionKeys Keys { get; }

        /// <summary>
        /// <c>true</c> when the server verified and accepted the client's 0-RTT <c>CLIENT_HELLO</c> early payload
        /// (skipping <c>CLIENT_FINISH</c> and immediately upgrading to forward-secret session keys).
        /// </summary>
        public bool ZeroRttAccepted { get; }

        /// <summary>
        /// Decrypted 0-RTT early payload received on the server when <see cref="ZeroRttAccepted"/> is <c>true</c>.
        /// </summary>
        public ReadOnlyMemory<byte> EarlyData { get; }

        /// <summary>
        /// Server's semi-static 0-RTT ticket key identifier advertised in <c>SERVER_HELLO</c> (0 if disabled).
        /// </summary>
        public uint ServerTicketKeyId { get; }

        /// <summary>
        /// Server's semi-static NIST P-256 public key SPKI advertised in <c>SERVER_HELLO</c> for future 0-RTT connections.
        /// </summary>
        public ReadOnlyMemory<byte> ServerStaticPublicKey { get; }

        public SharkHandshakeResult(
            int sessionId,
            string cipherName,
            string authenticatorName,
            TunnelSessionKeys keys,
            bool zeroRttAccepted = false,
            ReadOnlyMemory<byte> earlyData = default,
            uint serverTicketKeyId = 0,
            ReadOnlyMemory<byte> serverStaticPublicKey = default)
        {
            SessionId = sessionId;
            CipherName = cipherName;
            AuthenticatorName = authenticatorName;
            Keys = keys;
            ZeroRttAccepted = zeroRttAccepted;
            EarlyData = earlyData;
            ServerTicketKeyId = serverTicketKeyId;
            ServerStaticPublicKey = serverStaticPublicKey;
        }

        public void Dispose()
        {
            Keys.Dispose();
        }
    }
}
