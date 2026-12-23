using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability.Domain.Telemetry;

internal sealed class OtlpNetworkPolicy
{
    public Guid Id { get; private set; } = Guid.CreateVersion7();
    public long RowId { get; private set; }
    public string Name { get; private set; } = "central";
    public bool AllowAll { get; private set; }
    public string NetworksJson { get; private set; } = "[]";
    public byte[] Version { get; private set; } = [];
    public Guid UpdatedBy { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public OtlpNetworks Snapshot() => new(AllowAll, JsonSerializer.Deserialize<string[]>(NetworksJson)
        ?? throw new InvalidOperationException("Missing OTLP network list."), Convert.ToBase64String(Version));

    public bool TryApply(OtlpNetworks policy, Guid actor)
    {
        if (!policy.AllowAll)
        {
            if (policy.Networks.Length == 0) return false;
            HashSet<string> networks = new(StringComparer.Ordinal);
            foreach (string? entry in policy.Networks)
            {
                if (string.IsNullOrWhiteSpace(entry) || entry.Contains('%')) return false;
                string text = entry.Trim();
                int slash = text.IndexOf('/');
                string host = slash < 0 ? text : text[..slash];
                if (!IPAddress.TryParse(host, out IPAddress? address) || address.IsIPv4MappedToIPv6 ||
                    address.AddressFamily == AddressFamily.InterNetwork && host != address.ToString()) return false;
                if (slash < 0) text += address.AddressFamily == AddressFamily.InterNetwork ? "/32" : "/128";
                if (!IPNetwork.TryParse(text, out IPNetwork network) || !address.Equals(network.BaseAddress)) return false;
                networks.Add(network.ToString());
            }
            NetworksJson = JsonSerializer.Serialize(networks);
        }
        AllowAll = policy.AllowAll;
        UpdatedBy = actor;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }
}
