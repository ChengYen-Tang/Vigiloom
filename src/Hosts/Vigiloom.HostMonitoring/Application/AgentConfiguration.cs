using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentConfiguration
{
    public static bool Valid(AgentSettingsOverrides? layer) => AgentOverridesValidation.Valid(layer);
    private static AgentSettings Resolve(AgentSettings basis, AgentSettingsOverrides layer) => new(
        layer.HeartbeatSeconds ?? basis.HeartbeatSeconds, layer.SettingsPollSeconds ?? basis.SettingsPollSeconds,
        layer.BatchIntervalSeconds ?? basis.BatchIntervalSeconds);
    private static AgentSettingsOverrides Values(AgentSetting? row) => new(row?.HeartbeatSeconds, row?.SettingsPollSeconds, row?.BatchIntervalSeconds);

    internal static AgentSettingsView ToView(Guid? deviceId, IReadOnlyList<AgentSetting> rows)
    {
        AgentSetting? platform = rows.SingleOrDefault(x => x.DeviceId is null);
        AgentSetting? device = deviceId is null ? null : rows.SingleOrDefault(x => x.DeviceId == deviceId);
        AgentSettings inherited = deviceId is null ? AgentSettings.Default : Resolve(AgentSettings.Default, Values(platform));
        AgentSettings? effective = Resolve(AgentSettings.Default, Values(platform));
        if (device is not null) effective = Resolve(effective, Values(device));
        AgentSetting? scope = deviceId is null ? platform : device;
        return new(deviceId, Values(scope), scope is null ? "" : Convert.ToBase64String(scope.Version), AgentSettingsSnapshot.Create(effective), AgentSettingsSnapshot.Create(inherited));
    }

}
