using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Web.Events;

namespace Vigiloom.Web.Workspace;

internal sealed class WorkspaceAlertHistory(INotificationReader alerts, RemoteResourceNames resources)
{
    public async Task<WorkspaceAlert[]> ReadAsync(Guid? group, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        List<AlertEpisode> episodes = [];
        DateOnly earliest = DateOnly.FromDateTime(start.UtcDateTime);
        DateOnly latest = DateOnly.FromDateTime(end.AddTicks(-1).UtcDateTime);
        for (int page = 1; ; page++)
        {
            AlertEpisodePage result = await alerts.GetEpisodesAsync(new(page, Start: earliest, End: latest), token);
            episodes.AddRange(result.Items.Where(item =>
                item.Source is "ping" or "service-health" && item.OpenedAt >= start && item.OpenedAt < end));
            if (!result.HasMore || result.Items.Count == 0) break;
        }

        HashSet<Guid> deviceIds = episodes.Where(item => item.Source == "ping").Select(item => item.ResourceId).ToHashSet();
        HashSet<Guid> serviceIds = episodes.Where(item => item.Source == "service-health").Select(item => item.ResourceId).ToHashSet();
        ResourceNames scope = await resources.ReadMonitoringAsync(group, deviceIds, serviceIds, token);
        List<WorkspaceAlert> selected = [];
        foreach (AlertEpisode episode in episodes.DistinctBy(item => (item.Source, item.Id)))
        {
            bool isDevice = episode.Source == "ping";
            Dictionary<Guid, string> names = isDevice ? scope.Devices : scope.Services;
            if (names.TryGetValue(episode.ResourceId, out string? name))
                selected.Add(new WorkspaceAlert(episode.ResourceId, name, isDevice, episode.OpenedAt));
        }
        return selected.ToArray();
    }
}

internal sealed record WorkspaceAlert(Guid ResourceId, string Name, bool IsDevice, DateTimeOffset OpenedAt);
