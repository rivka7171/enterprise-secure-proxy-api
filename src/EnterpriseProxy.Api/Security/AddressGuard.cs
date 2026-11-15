using System.Net;
using System.Net.Sockets;

namespace EnterpriseProxy.Api.Security;

/// <summary>
/// Decides whether the proxy may connect to an address. Loopback, link-local (which includes the
/// cloud metadata address 169.254.169.254), unspecified, multicast and reserved ranges are always blocked. Private ranges are blocked unless the destination explicitly allows them.
/// </summary>
public static class AddressGuard
{
    public static bool IsBlocked(IPAddress address, bool allowPrivate)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            // Deprecated IPv4-compatible form (::a.b.c.d) can smuggle an IPv4 address.
            if (bytes.Take(12).All(b => b == 0))
            {
                return true;
            }

            var uniqueLocal = (bytes[0] & 0xFE) == 0xFC; // fc00::/7
            return uniqueLocal && !allowPrivate;
        }

        if (bytes[0] == 0 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224)
        {
            return true;
        }

        var isPrivate = bytes[0] == 10
                        || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                        || (bytes[0] == 192 && bytes[1] == 168)
                        || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
        return isPrivate && !allowPrivate;
    }

    public static bool IsLocalName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}
