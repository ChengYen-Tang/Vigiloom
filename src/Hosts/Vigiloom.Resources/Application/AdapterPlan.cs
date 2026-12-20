using System.Text.Json;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Resources.Application;

internal sealed record AdapterPlan(AdapterSelection Selection, string[] ManualTargets, Dictionary<string, string> ByAddress)
{
    public static AdapterPlan? Read(string? json) => json is null ? null : JsonSerializer.Deserialize<AdapterPlan>(json);

    public AdapterPlan Resolve(NetworkAdapterInfo[] adapters)
    {
        HashSet<string> selected = Selection.AdapterIds.ToHashSet(StringComparer.Ordinal);
        Dictionary<string, string> targets = new(StringComparer.Ordinal);
        foreach (NetworkAdapterInfo adapter in adapters)
        {
            if (!selected.Contains(adapter.Id)) continue;
            foreach (string address in adapter.PingAddresses(Selection.IncludeIPv6))
                targets.TryAdd(address, adapter.Id);
        }
        return this with { ByAddress = targets };
    }
}
