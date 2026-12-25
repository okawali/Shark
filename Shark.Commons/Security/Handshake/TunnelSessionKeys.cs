using Shark.Security.Crypto;
using System;
using System.Security.Cryptography;

namespace Shark.Security.Handshake
{
    /// <summary>
    /// Directional session keys and base IVs derived from a Shark v9 mutual handshake.
    /// Dispose immediately after constructing <see cref="TunnelCipherSession"/> to zeroize raw key buffers.
    /// </summary>
    public sealed class TunnelSessionKeys : IDisposable
    {
        private readonly byte[] _clientToServerKey;
        private readonly byte[] _clientToServerBaseIv;
        private readonly byte[] _serverToClientKey;
        private readonly byte[] _serverToClientBaseIv;
        private bool _disposed;

        public ReadOnlySpan<byte> ClientToServerKey
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _clientToServerKey;
            }
        }

        public ReadOnlySpan<byte> ClientToServerBaseIv
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _clientToServerBaseIv;
            }
        }

        public ReadOnlySpan<byte> ServerToClientKey
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _serverToClientKey;
            }
        }

        public ReadOnlySpan<byte> ServerToClientBaseIv
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _serverToClientBaseIv;
            }
        }

        internal TunnelSessionKeys(
            byte[] clientToServerKey,
            byte[] clientToServerBaseIv,
            byte[] serverToClientKey,
            byte[] serverToClientBaseIv)
        {
            _clientToServerKey = clientToServerKey;
            _clientToServerBaseIv = clientToServerBaseIv;
            _serverToClientKey = serverToClientKey;
            _serverToClientBaseIv = serverToClientBaseIv;
        }

        /// <summary>
        /// Creates a client-role <see cref="TunnelCipherSession"/> (sends with C→S key/IV, receives with S→C key/IV).
        /// </summary>
        public TunnelCipherSession CreateClientSession(ISymmetricCipher sendCipher, ISymmetricCipher receiveCipher)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new TunnelCipherSession(
                sendCipher,
                receiveCipher,
                _clientToServerKey,
                _clientToServerBaseIv,
                _serverToClientKey,
                _serverToClientBaseIv);
        }

        /// <summary>
        /// Creates a server-role <see cref="TunnelCipherSession"/> (sends with S→C key/IV, receives with C→S key/IV).
        /// </summary>
        public TunnelCipherSession CreateServerSession(ISymmetricCipher sendCipher, ISymmetricCipher receiveCipher)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new TunnelCipherSession(
                sendCipher,
                receiveCipher,
                _serverToClientKey,
                _serverToClientBaseIv,
                _clientToServerKey,
                _clientToServerBaseIv);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CryptographicOperations.ZeroMemory(_clientToServerKey);
            CryptographicOperations.ZeroMemory(_clientToServerBaseIv);
            CryptographicOperations.ZeroMemory(_serverToClientKey);
            CryptographicOperations.ZeroMemory(_serverToClientBaseIv);
        }
    }
}
