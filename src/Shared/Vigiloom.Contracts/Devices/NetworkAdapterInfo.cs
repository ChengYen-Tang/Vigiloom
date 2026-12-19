using System.Net;
using System.Net.Sockets;

namespace Vigiloom.Contracts.Devices;

public sealed record NetworkAdapterInfo(string Id, string Name, string? MacAddress, string[] Addresses)
{
    // The central monitor cannot use the Agent's loopback or link-local scope.
    public IEnumerable<string> PingAddresses(bool includeIPv6)
    {
        foreach (string address in Addresses)
        {
            if (!IPAddress.TryParse(address, out IPAddress? ip) || IPAddress.IsLoopback(ip)) continue;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                if (IsUnicast(ip)) yield return ip.ToString();
            }
            else if (includeIPv6 && !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast && !ip.IsIPv4MappedToIPv6 &&
                     ip.ScopeId == 0 && !ip.Equals(IPAddress.IPv6Any)) yield return ip.ToString();
        }
    }

    private static bool IsUnicast(IPAddress ip)
    {
        Span<byte> bytes = stackalloc byte[4];
        return ip.TryWriteBytes(bytes, out _) && bytes[0] is > 0 and < 224 && bytes is not [169, 254, ..];
    }
}

public sealed record AdapterSelection(string[] AdapterIds, bool IncludeIPv6 = false);
