using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Hosting.Diagnostics;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting;

/// <summary>Keeps outstanding collection errors, scoped to the Agent identity.</summary>
internal sealed class AgentModuleFailures(TimeProvider clock, AgentDiagnostics? diagnostics = null)
{
    private readonly Lock gate = new();
    private readonly Dictionary<AgentModule, (AgentSettingsOwner Owner, DateTimeOffset At)> failures = [];

    private AgentSettingsOwner? observedOwner;
    private AgentFeatures observed;

    private static AgentFeatures Feature(AgentModule module) => module switch
    {
        AgentModule.Metrics => AgentFeatures.Metrics,
        AgentModule.Inventory => AgentFeatures.Inventory,
        AgentModule.Logs => AgentFeatures.Logs,
        AgentModule.Baseline => AgentFeatures.Baseline,
        AgentModule.Integrity => AgentFeatures.Integrity,
        _ => AgentFeatures.None
    };

    public (AgentFeatures Ready, AgentModuleFailure[] Failures) Snapshot(AgentSettingsOwner owner)
    {
        lock (gate)
            return (observedOwner == owner ? observed : AgentFeatures.None,
                failures.Where(x => x.Value.Owner == owner).Select(x => new AgentModuleFailure(x.Key, x.Value.At)).ToArray());
    }

    public void Record(AgentSettingsOwner? owner, AgentModule module, Exception? error = null)
    {
        if (owner is null) return;
        bool first;
        lock (gate)
        {
            first = !failures.TryGetValue(module, out (AgentSettingsOwner Owner, DateTimeOffset At) previous) || previous.Owner != owner;
            failures[module] = (owner, clock.GetUtcNow());
            if (owner == observedOwner) observed &= ~Feature(module);
        }
        if (first) diagnostics?.Record($"Collection.{module}.Failed", error);
    }

    public void ReportSuccess(AgentSettingsOwner owner, AgentModule module)
    {
        diagnostics?.Collected();
        ClearFailure(owner, module, ready: true);
    }

    public void Reset(AgentSettingsOwner owner, AgentModule module) => ClearFailure(owner, module, ready: false);

    private void ClearFailure(AgentSettingsOwner owner, AgentModule module, bool ready)
    {
        lock (gate)
        {
            if (observedOwner != owner) { observedOwner = owner; observed = AgentFeatures.None; }
            if (ready) observed |= Feature(module);
            else observed &= ~Feature(module);
            if (failures.TryGetValue(module, out (AgentSettingsOwner Owner, DateTimeOffset At) failure) && failure.Owner == owner)
            {
                failures.Remove(module);
                if (ready) diagnostics?.Record($"Collection.{module}.Recovered");
            }
        }
    }
}

// Each worker owns one set and serializes its own source reads.
internal sealed class SourceFailures<TKey> where TKey : notnull
{
    private readonly HashSet<TKey> outstanding = [];
    public void Add(TKey key) => outstanding.Add(key);
    public void Clear() => outstanding.Clear();
    public bool RetiredLastFailure(HashSet<TKey> active)
    {
        if (outstanding.Count == 0) return false;
        outstanding.IntersectWith(active);
        return outstanding.Count == 0;
    }

    public bool Recovered(TKey key)
    {
        outstanding.Remove(key);
        return outstanding.Count == 0;
    }
}
