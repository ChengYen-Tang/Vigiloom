namespace Vigiloom.Contracts.Agent;

public static class AgentOverridesValidation
{
    public static bool Valid(AgentSettingsOverrides? layer)
    {
        if (layer is null || layer.Features is { } features && !features.IsValid()) return false;
        AgentSettings basis = AgentSettings.Default;
        return new AgentSettings(layer.HeartbeatSeconds ?? basis.HeartbeatSeconds, layer.SettingsPollSeconds ?? basis.SettingsPollSeconds,
            layer.BatchIntervalSeconds ?? basis.BatchIntervalSeconds).IsValid();
    }

    public static bool Valid(AgentQueueCapacityOverrides? layer)
    {
        if (layer is null) return false;
        AgentQueueCapacity basis = AgentQueueCapacity.Default;
        return new AgentQueueCapacity(layer.PayloadBytes ?? basis.PayloadBytes, layer.BatchCount ?? basis.BatchCount).IsValid();
    }

    public static bool Valid(AgentMetricSettingsOverrides? layer)
    {
        if (layer is null) return false;
        AgentMetricSettings basis = AgentMetricSettings.Default;
        return new AgentMetricSettings(layer.HostIntervalSeconds ?? basis.HostIntervalSeconds, layer.ProcessIntervalSeconds ?? basis.ProcessIntervalSeconds,
            layer.CpuMillisecondsPerMinute ?? basis.CpuMillisecondsPerMinute, layer.WorkingSetLimitMiB ?? basis.WorkingSetLimitMiB,
            layer.ProcessCollectionBudgetMs ?? basis.ProcessCollectionBudgetMs, layer.IoLimitMiBPerMinute ?? basis.IoLimitMiBPerMinute).IsValid();
    }
    public static bool Valid(Inventory.InventorySettingsOverrides? layer) => layer is not null &&
        new Inventory.InventorySettings(layer.ScanIntervalSeconds ?? Inventory.InventorySettings.Default.ScanIntervalSeconds).IsValid();
}
