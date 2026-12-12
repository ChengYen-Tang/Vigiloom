using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentQueueCapacityConfiguration
{
    public static bool Valid(AgentQueueCapacityOverrides? layer) => AgentOverridesValidation.Valid(layer);
    private static AgentQueueCapacity Resolve(AgentQueueCapacity basis, AgentQueueCapacityOverrides layer) =>
        new(layer.PayloadBytes ?? basis.PayloadBytes, layer.BatchCount ?? basis.BatchCount);
    private static AgentQueueCapacityOverrides Values(AgentQueueCapacitySetting? row) => new(row?.PayloadBytes, row?.BatchCount);
    internal static AgentQueueCapacityView ToView(Guid? deviceId, IReadOnlyList<AgentQueueCapacitySetting> rows)
    {
        AgentQueueCapacitySetting? platform = rows.SingleOrDefault(x => x.DeviceId is null);
        AgentQueueCapacitySetting? device = deviceId is null ? null : rows.SingleOrDefault(x => x.DeviceId == deviceId);
        AgentQueueCapacity inherited = deviceId is null ? AgentQueueCapacity.Default : Resolve(AgentQueueCapacity.Default, Values(platform));
        AgentQueueCapacity? effective = device is null ? inherited : Resolve(inherited, Values(device));
        AgentQueueCapacitySetting? scope = deviceId is null ? platform : device;
        if (deviceId is null) effective = Resolve(AgentQueueCapacity.Default, Values(platform));
        return new(deviceId, Values(scope), scope is null ? "" : Convert.ToBase64String(scope.Version),
            AgentQueueCapacitySnapshot.Create(effective), AgentQueueCapacitySnapshot.Create(inherited));
    }
}
