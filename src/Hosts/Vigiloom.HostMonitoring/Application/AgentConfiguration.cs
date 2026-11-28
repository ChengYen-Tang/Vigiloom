using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentConfiguration
{
    public static bool Valid(AgentSettingsOverrides? layer) => layer is not null && Resolve(AgentSettings.Default, layer).IsValid();
    private static AgentSettings Resolve(AgentSettings basis, AgentSettingsOverrides layer) => new(
        layer.HeartbeatSeconds ?? basis.HeartbeatSeconds, layer.SettingsPollSeconds ?? basis.SettingsPollSeconds,
        layer.BatchIntervalSeconds ?? basis.BatchIntervalSeconds);
    private static AgentSettingsOverrides Values(AgentSetting? row) => new(row?.HeartbeatSeconds, row?.SettingsPollSeconds, row?.BatchIntervalSeconds);

    internal static AgentSettingsView ToView(Guid? deviceId, IReadOnlyList<AgentSetting> rows)
    {
        var platform = rows.SingleOrDefault(x => x.DeviceId is null);
        var device = deviceId is null ? null : rows.SingleOrDefault(x => x.DeviceId == deviceId);
        var inherited = deviceId is null ? AgentSettings.Default : Resolve(AgentSettings.Default, Values(platform));
        var effective = Resolve(AgentSettings.Default, Values(platform));
        if (device is not null) effective = Resolve(effective, Values(device));
        var scope = deviceId is null ? platform : device;
        return new(deviceId, Values(scope), scope is null ? "" : Convert.ToBase64String(scope.Version), AgentSettingsSnapshot.Create(effective), AgentSettingsSnapshot.Create(inherited));
    }

}
