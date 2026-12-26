using Vigiloom.Contracts.Events;

namespace Vigiloom.Infrastructure.Clients.Activity;

public sealed class EventTimelineReader(RemoteTimelineReader remote)
{
    private static readonly string[] Sources = ["host-log", "service-log", "service-trace", "service-health", "inventory", "integrity", "sigma", "vulnerability", "baseline", "ioc", "yara"];

    public Task<int> GetSecurityCountAsync(DateTimeOffset from, DateTimeOffset until, Guid? groupId, CancellationToken token) =>
        remote.GetSecurityCountAsync(from, until, groupId, token);

    public async Task<EventTimelinePage> GetAsync(EventTimelineQuery query, CancellationToken token)
    {
        DateTimeOffset start = query.From.ToUniversalTime(); DateTimeOffset end = query.Until.ToUniversalTime();
        if (end <= start || end - start > TimeSpan.FromDays(31) || query.Page is < 1 or > 20 ||
            query.GroupId is { Version: not 7 } || query.Source is { Length: > 0 } source && !Sources.Contains(source, StringComparer.Ordinal))
            throw new ArgumentException("Invalid event query.");
        return await remote.GetAsync(query, token);
    }
}
