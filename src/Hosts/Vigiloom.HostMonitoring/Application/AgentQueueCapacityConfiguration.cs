using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentQueueCapacityConfiguration
{
    public static bool Valid(AgentQueueCapacityOverrides? layer) => layer is not null && Resolve(AgentQueueCapacity.Default, layer).IsValid();
    private static AgentQueueCapacity Resolve(AgentQueueCapacity basis, AgentQueueCapacityOverrides layer) =>
        new(layer.PayloadBytes ?? basis.PayloadBytes, layer.BatchCount ?? basis.BatchCount);
    private static AgentQueueCapacityOverrides Values(AgentQueueCapacitySetting? row) => new(row?.PayloadBytes, row?.BatchCount);
    internal static AgentQueueCapacityView ToView(Guid? deviceId, IReadOnlyList<AgentQueueCapacitySetting> rows)
    {
        var platform = rows.SingleOrDefault(x => x.DeviceId is null);
        var device = deviceId is null ? null : rows.SingleOrDefault(x => x.DeviceId == deviceId);
        var inherited = deviceId is null ? AgentQueueCapacity.Default : Resolve(AgentQueueCapacity.Default, Values(platform));
        var effective = device is null ? inherited : Resolve(inherited, Values(device));
        var scope = deviceId is null ? platform : device;
        if (deviceId is null) effective = Resolve(AgentQueueCapacity.Default, Values(platform));
        return new(deviceId, Values(scope), scope is null ? "" : Convert.ToBase64String(scope.Version),
            AgentQueueCapacitySnapshot.Create(effective), AgentQueueCapacitySnapshot.Create(inherited));
    }
}
