using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentMetricConfiguration
{
    public static bool Valid(AgentMetricSettingsOverrides? layer) => AgentOverridesValidation.Valid(layer);
    private static AgentMetricSettings Resolve(AgentMetricSettings basis, AgentMetricSettingsOverrides layer) =>
        new(layer.HostIntervalSeconds ?? basis.HostIntervalSeconds, layer.ProcessIntervalSeconds ?? basis.ProcessIntervalSeconds,
            layer.CpuMillisecondsPerMinute ?? basis.CpuMillisecondsPerMinute, layer.WorkingSetLimitMiB ?? basis.WorkingSetLimitMiB,
            layer.ProcessCollectionBudgetMs ?? basis.ProcessCollectionBudgetMs,
            layer.IoLimitMiBPerMinute ?? basis.IoLimitMiBPerMinute);
    private static AgentMetricSettingsOverrides Values(AgentMetricSetting? row) => new(row?.HostIntervalSeconds, row?.ProcessIntervalSeconds, row?.CpuMillisecondsPerMinute, row?.WorkingSetLimitMiB, row?.ProcessCollectionBudgetMs, row?.IoLimitMiBPerMinute);
    internal static AgentMetricSettingsView ToView(Guid? deviceId, IReadOnlyList<AgentMetricSetting> rows)
    {
        AgentMetricSetting? platform = rows.SingleOrDefault(x => x.DeviceId is null);
        AgentMetricSetting? device = deviceId is null ? null : rows.SingleOrDefault(x => x.DeviceId == deviceId);
        AgentMetricSettings inherited = deviceId is null ? AgentMetricSettings.Default : Resolve(AgentMetricSettings.Default, Values(platform));
        AgentMetricSettings effective = deviceId is null ? Resolve(inherited, Values(platform)) : Resolve(inherited, Values(device));
        AgentMetricSetting? scope = deviceId is null ? platform : device;
        return new(deviceId, Values(scope), scope is null ? "" : Convert.ToBase64String(scope.Version),
            AgentMetricSettingsSnapshot.Create(effective), AgentMetricSettingsSnapshot.Create(inherited));
    }
}
