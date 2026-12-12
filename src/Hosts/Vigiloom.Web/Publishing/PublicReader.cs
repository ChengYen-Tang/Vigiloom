using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

/// <summary>Reads published status through the owning services.</summary>
internal sealed class PublicReader(RemotePublicReader remote)
{
    public const int MaximumPage = 1000;

    public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken token) => remote.GroupsAsync(search, page, token);
    public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.GroupAsync(id, token) : Task.FromResult<PublicGroup?>(null);
    public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken token) => remote.DevicesAsync(search, page, groupId, token);
    public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.DeviceAsync(id, token) : Task.FromResult<PublicDevice?>(null);
    public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken token) => remote.ServicesAsync(search, page, groupId, token);
    public Task<PublicService?> ServiceAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.ServiceAsync(id, token) : Task.FromResult<PublicService?>(null);

    public async Task<PublicStatusSummary?> SummaryAsync(string? search, Guid? groupId, CancellationToken token)
    {
        Task<(int Total, int Affected, int Healthy)?> devices = CountAsync(
            (page, ct) => DevicesAsync(search, page, groupId, ct), item => item.Id,
            PublicStatusSummary.IsOffline, PublicStatusSummary.IsReachable, token);
        Task<(int Total, int Affected, int Healthy)?> services = CountAsync(
            (page, ct) => ServicesAsync(search, page, groupId, ct), item => item.Id,
            PublicStatusSummary.IsAffected, PublicStatusSummary.IsHealthy, token);
        await Task.WhenAll(devices, services);
        (int Total, int Affected, int Healthy)? deviceSummary = await devices;
        (int Total, int Affected, int Healthy)? serviceSummary = await services;
        return deviceSummary is { } d && serviceSummary is { } s
            ? new(d.Total, d.Affected, s.Total, s.Affected) { ReachableDevices = d.Healthy, HealthyServices = s.Healthy }
            : null;
    }

    private static async Task<(int Total, int Affected, int Healthy)?> CountAsync<T>(
        Func<int, CancellationToken, Task<PublicPage<T>>> read, Func<T, Guid> id, Func<T, bool> affected,
        Func<T, bool> healthy, CancellationToken token)
    {
        HashSet<Guid> seen = [];
        int affectedCount = 0, healthyCount = 0;
        for (int page = 1; page <= MaximumPage; page++)
        {
            PublicPage<T> result = await read(page, token);
            foreach (T item in result.Items)
            {
                if (!seen.Add(id(item))) continue;
                if (affected(item)) affectedCount++;
                if (healthy(item)) healthyCount++;
            }
            if (!result.HasMore) return (seen.Count, affectedCount, healthyCount);
        }
        return null;
    }
}
