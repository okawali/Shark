using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Shark.Client.Proxy.Socks5.Utils
{
    internal static class AddressUtils
    {
        public static string GetValidLocalIpAddress(IPEndPoint endPoint)
        {
            var address = endPoint.Address.IsIPv4MappedToIPv6
                ? endPoint.Address.MapToIPv4()
                : endPoint.Address;

            if (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
            {
                return address.ToString();
            }

            return GetInterfaceIp(address.AddressFamily);
        }

        private static string GetInterfaceIp(AddressFamily addressFamily)
        {
            IPAddress? linkLocalFallback = null;
            try
            {
                foreach (var item in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (item.OperationalStatus != OperationalStatus.Up
                        || item.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    foreach (UnicastIPAddressInformation ip in item.GetIPProperties().UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily != addressFamily || IPAddress.IsLoopback(ip.Address))
                        {
                            continue;
                        }

                        if (!ip.Address.IsIPv6LinkLocal)
                        {
                            return ip.Address.ToString();
                        }

                        linkLocalFallback ??= ip.Address;
                    }
                }
            }
            catch
            {
                // Fall back to loopback below if NIC enumeration fails in restricted environments.
            }

            if (linkLocalFallback is not null)
            {
                return linkLocalFallback.ToString();
            }

            return addressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.IPv6Loopback.ToString()
                : IPAddress.Loopback.ToString();
        }
    }
}
