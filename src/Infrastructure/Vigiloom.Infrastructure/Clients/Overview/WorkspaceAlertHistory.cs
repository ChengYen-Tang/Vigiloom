using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Infrastructure.Clients.Platform;

namespace Vigiloom.Infrastructure.Clients.Overview;

public sealed class WorkspaceAlertHistory(RemoteNotificationReader alerts, RemoteResourceNames resources)
{
    public async Task<WorkspaceAlert[]> ReadAsync(Guid? group, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        AlertTrendPoint[] episodes = await alerts.GetTrendAsync(start, end, token);
        HashSet<Guid> deviceIds = [];
        HashSet<Guid> serviceIds = [];
        foreach (AlertTrendPoint episode in episodes)
            (episode.IsDevice ? deviceIds : serviceIds).Add(episode.ResourceId);
        ResourceNames scope = await resources.ReadMonitoringAsync(group, deviceIds, serviceIds, token);
        List<WorkspaceAlert> selected = [];
        foreach (AlertTrendPoint episode in episodes)
        {
            bool isDevice = episode.IsDevice;
            Dictionary<Guid, string> names = isDevice ? scope.Devices : scope.Services;
            if (names.TryGetValue(episode.ResourceId, out string? name))
                selected.Add(new WorkspaceAlert(episode.ResourceId, name, isDevice, episode.OpenedAt));
        }
        return selected.ToArray();
    }
}

public sealed record WorkspaceAlert(Guid ResourceId, string Name, bool IsDevice, DateTimeOffset OpenedAt);
