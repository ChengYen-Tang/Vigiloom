using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.HostMonitoring.Esxi;

internal static class RuntimeRows
{
    internal static EsxiProcess Process(XElement row) =>
        new(Id(Field(row, "id") ?? Field(row, "worldId")) ?? throw new FormatException(),
            Field(row, "name") ?? throw new FormatException(), Id(Field(row, "cartelId")));

    internal static EsxiListener? Listener(XElement row)
    {
        string protocol = (Field(row, "proto") ?? Field(row, "protocol"))?.ToLowerInvariant() ?? throw new FormatException();
        string? state = Field(row, "state");
        if (protocol == "tcp")
        {
            if (state is null) throw new FormatException();
            if (!state.Equals("LISTEN", StringComparison.OrdinalIgnoreCase)) return null;
        }
        else if (protocol == "udp")
        {
            // An unconnected UDP socket has a wildcard peer. Never retain a remote endpoint.
            IPEndPoint peer = Endpoint(Field(row, "foreignAddress"), Field(row, "foreignPort"));
            if (peer.Port != 0 || !(peer.Address.Equals(IPAddress.Any) || peer.Address.Equals(IPAddress.IPv6Any))) return null;
        }
        else return null;

        IPEndPoint local = Endpoint(Field(row, "localAddress"), Field(row, "localPort"));
        if (local.Port == 0) return null;
        // World IDs can be reused. Use only the owner reported with this socket.
        return new(protocol, local.Address.ToString(), local.Port, Id(Field(row, "worldId")), Field(row, "worldName"));
    }

    private static IPEndPoint Endpoint(string? address, string? port)
    {
        if (address is null) throw new FormatException();
        if (port is null)
        {
            int separator = address.LastIndexOf(':');
            if (separator <= 0) throw new FormatException();
            port = address[(separator + 1)..];
            address = address[..separator];
        }
        if (!IPAddress.TryParse(address, out IPAddress? ip) ||
            !ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number))
            throw new FormatException();
        return new(ip, number);
    }

    private static long? Id(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;

    private static string? Field(XElement row, string name)
    {
        foreach (XElement field in row.Elements())
            if (name.Equals(field.Name.LocalName, StringComparison.OrdinalIgnoreCase))
                return field.Value.Trim() is { Length: > 0 } value ? value : null;
        return null;
    }
}
