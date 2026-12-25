using System;

namespace Shark.Data
{
    public enum RemoteType : byte
    {
        Tcp = 0,
        Udp = 1
    }

    public class HostData
    {
        public string Address { set; get; } = string.Empty;
        public ushort Port { set; get; }
        public RemoteType Type { set; get; }

        public bool IsUdp => Type == RemoteType.Udp;

        public void Validate()
        {
            if (!Enum.IsDefined(Type))
            {
                throw new SharkException($"Unsupported remote type {(byte)Type}.");
            }

            if (Type == RemoteType.Tcp)
            {
                if (string.IsNullOrWhiteSpace(Address))
                {
                    throw new SharkException("Target TCP address must not be empty.");
                }

                if (Port == 0)
                {
                    throw new SharkException("Target TCP port must be greater than 0.");
                }
            }
        }

        public override string ToString() => $"{Address}:{Port}/{Type}";
    }
}
