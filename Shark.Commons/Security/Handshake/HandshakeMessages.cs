using System;

namespace Shark.Security.Handshake
{
    public enum ZeroRttMode : byte
    {
        None = 0,
        Psk = 1,
        Ticket = 2
    }

    public readonly record struct ClientHelloMessage(
        int SessionId,
        byte[] ClientNonce,
        string CipherName,
        string AuthenticatorName,
        byte[] ClientEphemeralPublicKey,
        ZeroRttMode ZeroRttMode = ZeroRttMode.None,
        uint TicketKeyId = 0,
        byte[]? EarlyCiphertext = null);

    public readonly record struct ServerHelloMessage(
        int SessionId,
        byte[] ServerNonce,
        byte[] ServerEphemeralPublicKey,
        bool ZeroRttAccepted,
        uint TicketKeyId,
        byte[] ServerStaticPublicKey,
        byte[] ServerAuthTag);

    public readonly record struct ClientFinishMessage(
        int SessionId,
        byte[] ClientAuthTag);
}
