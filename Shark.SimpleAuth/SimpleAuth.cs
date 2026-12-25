using Microsoft.Extensions.Configuration;
using Norgerman.Cryptography.Scrypt;
using Shark.Security.Authentication;
using System;
using System.Security.Cryptography;
using System.Text;

namespace Shark.SimpleAuth
{
    public sealed class SimpleAuthenticator : IAuthenticator
    {
        public const int ScryptCostN = 16_384;
        public const int ScryptBlockSizeR = 8;
        public const int ScryptParallelismP = 1;
        public const int PreSharedKeyLength = 32;
        private const string SaltPrefix = "shark-v9-simpleauth:";

        private readonly byte[] _psk;

        public string Name => "simple";
        public bool RequiresAuthentication => true;

        public SimpleAuthenticator(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var user = configuration["simpleAuth:user"];
            var password = configuration["simpleAuth:password"];

            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException(
                    "SimpleAuthenticator requires non-empty 'simpleAuth:user' and 'simpleAuth:password' configuration values.");
            }

            byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
            byte[] saltBytes = Encoding.UTF8.GetBytes(SaltPrefix + user);
            try
            {
                _psk = ScryptUtil.Scrypt(
                    passwordBytes,
                    saltBytes,
                    ScryptCostN,
                    ScryptBlockSizeR,
                    ScryptParallelismP,
                    PreSharedKeyLength);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }
        }

        public ReadOnlyMemory<byte> GetPreSharedKey() => _psk;
    }
}
