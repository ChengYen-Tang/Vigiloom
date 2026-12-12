using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Web.Groups;

namespace Vigiloom.Web.Workspace;

internal sealed class WorkspaceAlertHistory(INotificationReader alerts, IDeviceManagement devices, IServiceMembership membership)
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
        Task<Dictionary<Guid, string>> deviceNames = ReadDevicesAsync(group, deviceIds, token);
        Task<Dictionary<Guid, string>> serviceNames = ReadServicesAsync(group, serviceIds, token);
        await Task.WhenAll(deviceNames, serviceNames);
        Dictionary<Guid, string> selectedDevices = await deviceNames;
        Dictionary<Guid, string> selectedServices = await serviceNames;
        List<WorkspaceAlert> selected = [];
        foreach (AlertEpisode episode in episodes.DistinctBy(item => (item.Source, item.Id)))
        {
            bool isDevice = episode.Source == "ping";
            Dictionary<Guid, string> names = isDevice ? selectedDevices : selectedServices;
            if (names.TryGetValue(episode.ResourceId, out string? name))
                selected.Add(new WorkspaceAlert(episode.ResourceId, name, isDevice, episode.OpenedAt));
        }
        return selected.ToArray();
    }

    private async Task<Dictionary<Guid, string>> ReadDevicesAsync(Guid? group, HashSet<Guid> relevant, CancellationToken token)
    {
        Dictionary<Guid, string> names = [];
        for (int page = 1; relevant.Count > names.Count; page++)
        {
            DevicePage result = await devices.ListForOverviewAsync(page, token, group, excludeSelf: group is null);
            foreach (DeviceDetails item in result.Items)
                if (relevant.Contains(item.Id)) names[item.Id] = item.Name;
            if (result.Items.Count == 0 || (long)page * result.PageSize >= result.Total) break;
        }
        return names;
    }

    private async Task<Dictionary<Guid, string>> ReadServicesAsync(Guid? group, HashSet<Guid> relevant, CancellationToken token)
    {
        Dictionary<Guid, string> names = [];
        for (int page = 1; relevant.Count > names.Count; page++)
        {
            GroupServicePage result = await membership.ListAsync(group, false, group.HasValue ? true : null, null, page, token, excludeSelf: group is null);
            foreach (GroupService item in result.Items)
                if (relevant.Contains(item.Id)) names[item.Id] = item.Name;
            if (result.Items.Count == 0 || (long)page * result.PageSize >= result.Total) break;
        }
        return names;
    }
}

internal sealed record WorkspaceAlert(Guid ResourceId, string Name, bool IsDevice, DateTimeOffset OpenedAt);
