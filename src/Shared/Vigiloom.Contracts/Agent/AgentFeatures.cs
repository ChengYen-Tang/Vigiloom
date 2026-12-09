namespace Vigiloom.Contracts.Agent;

[Flags]
public enum AgentFeatures
{
    None = 0,
    Metrics = 1,
    Logs = 2,
    Inventory = 4,
    Integrity = 8,
    Baseline = 16,
    Yara = 32,
    All = Metrics | Logs | Inventory | Integrity | Baseline | Yara
}

public sealed record AgentFeatureOverrides(AgentFeatures Enabled, AgentFeatures Disabled)
{
    public bool IsValid() => ((Enabled | Disabled) & ~AgentFeatures.All) == 0 && (Enabled & Disabled) == 0;

    public AgentFeatures ApplyTo(AgentFeatures inherited) => (inherited | Enabled) & ~Disabled;
}
