using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Metrics;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Hosting.Metrics;

/// <summary>One immutable sample shared by the metrics and inventory workers of this Agent.</summary>
internal sealed class ProcessSamples(TimeProvider clock)
{
    private sealed record Sample(DateTimeOffset At, Dictionary<(int, long), ProcessUsage> Values);
    private readonly Lock gate = new();
    private AgentSettingsOwner? negotiatedOwner;
    private bool supportsSnapshots;
    private Sample? latest;

    public bool IsNegotiated(AgentSettingsOwner owner)
    {
        lock (gate) return owner == negotiatedOwner;
    }

    public void SetSupport(AgentSettingsOwner owner, bool supported)
    {
        lock (gate)
        {
            if (negotiatedOwner != owner || !supported) latest = null;
            negotiatedOwner = owner;
            supportsSnapshots = supported;
        }
    }

    /// <returns>False only when the collector must publish legacy metrics. Discard samples from a superseded owner.</returns>
    public bool Capture(AgentSettingsOwner owner, DateTimeOffset at, IReadOnlyList<ProcessRate> rates)
    {
        lock (gate)
        {
            if (owner != negotiatedOwner) return true;
            if (!supportsSnapshots) return false;
        }
        Dictionary<(int, long), ProcessUsage> values = new(rates.Count);
        foreach (ProcessRate rate in rates)
        {
            ProcessCounters item = rate.Counters;
            if (item.StartedUtcTicks <= at.UtcTicks)
                values.Add((item.Id, item.StartedUtcTicks), new(at, item.WorkingSetBytes, rate.CpuPercent,
                    rate.DiskReadBytesPerSecond, rate.DiskWriteBytesPerSecond));
        }
        lock (gate)
        {
            if (owner != negotiatedOwner) return true;
            if (!supportsSnapshots) return false;
            latest = new(at, values);
            return true;
        }
    }

    public IReadOnlyDictionary<(int, long), ProcessUsage>? Read(AgentSettingsOwner owner, TimeSpan maximumAge)
    {
        lock (gate)
        {
            if (owner != negotiatedOwner || latest is null) return null;
            TimeSpan age = clock.GetUtcNow() - latest.At;
            return age >= TimeSpan.Zero && age <= maximumAge ? latest.Values : null;
        }
    }

    public void Clear()
    {
        lock (gate) latest = null;
    }
}
