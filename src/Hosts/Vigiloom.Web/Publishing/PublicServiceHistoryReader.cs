using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Client.Services;

namespace Vigiloom.Web.Publishing;

/// <summary>Reads public history only within the service's explicitly authorized policy.</summary>
internal sealed class PublicServiceHistoryReader(RemotePublicReader remote, PublicObservationClient observation, BrowserTime? browserTime = null)
{
    public static bool Valid(DateTimeOffset from, DateTimeOffset to) => from.Offset == TimeSpan.Zero && to.Offset == TimeSpan.Zero &&
        from < to && to - from <= TimeSpan.FromDays(90);
    public static bool ValidPeriods(DateTimeOffset from, DateTimeOffset to) => Valid(from, to) && to - from <= TimeSpan.FromDays(1);

    public Task<PublicServiceHistory?> ReadAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        ReadCoreAsync(id, from, to, false, (first, last, _, intervals) => new PublicServiceHistory(ToDays(first, last, intervals, browserTime)), token);

    public Task<PublicServiceHealthPeriods?> ReadPeriodsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        if (!ValidPeriods(from, to)) throw new ArgumentException("A UTC history window of at most one day is required.");
        return ReadCoreAsync(id, from, to, true, static (_, _, now, intervals) => new PublicServiceHealthPeriods(ToPeriods(intervals), now), token);
    }

    private async Task<T?> ReadCoreAsync<T>(Guid id, DateTimeOffset from, DateTimeOffset to, bool requireDetails,
        Func<DateTimeOffset, DateTimeOffset, DateTimeOffset, IReadOnlyList<ServiceHealthInterval>, T> project, CancellationToken token) where T : class
    {
        if (id.Version != 7) return null;
        if (!Valid(from, to)) throw new ArgumentException("A UTC history window of at most 90 days is required.");
        PublishedServicePolicy? before = await remote.ServicePolicyAsync(id, token);
        if (before?.PublicSince is not { } publicSince ||
            (before.PolicyVersion != PublicationPolicy.ServiceHistoryDetailsVersion &&
             (requireDetails || before.PolicyVersion != PublicationPolicy.ServiceHistoryVersion))) return null;
        ServiceVersions? source = await RemoteVersionsAsync(observation, id, token);
        if (source is null) return null;
        DateTimeOffset now = await observation.TimeAsync(token);
        DateTimeOffset first = from > publicSince ? from : publicSince;
        DateTimeOffset oldest = now.AddDays(-90);
        if (first < oldest) first = oldest;
        DateTimeOffset last = to < now ? to : now;
        T result;
        if (first >= last) result = project(last, last, now, []);
        else
        {
            ServiceHealthHistory? rows = await observation.HistoryAsync(id, first, last, token);
            if (rows is null) return null;
            result = project(first, last, now, rows.Intervals);
        }
        ServiceVersions? current = await RemoteVersionsAsync(observation, id, token);
        return current is not null && source.Service.AsSpan().SequenceEqual(current.Service) &&
            before == await remote.ServicePolicyAsync(id, token) ? result : null;
    }

    private static async Task<ServiceVersions?> RemoteVersionsAsync(PublicObservationClient client, Guid id, CancellationToken token)
    {
        Dictionary<Guid, PublicObservationVersions> versions = await client.VersionsAsync([id], token);
        return versions.TryGetValue(id, out PublicObservationVersions? value) ? new(value.Service) : null;
    }

    private sealed record ServiceVersions(byte[] Service);

    internal static IReadOnlyList<PublicHealthPeriod> ToPeriods(IReadOnlyList<ServiceHealthInterval> intervals)
    {
        const int maximumPeriods = 512;
        List<PublicHealthPeriod>? result = new();
        foreach (ServiceHealthInterval? interval in intervals)
        {
            string state = interval.State switch
            {
                ServiceHealthState.Healthy => "Healthy",
                ServiceHealthState.Degraded => "Degraded",
                ServiceHealthState.Unhealthy => "Unhealthy",
                _ => "Unknown"
            };
            if (result.Count > 0 && result[^1].To == interval.Start && result[^1].State == state)
            {
                result[^1] = result[^1] with { To = interval.End };
                continue;
            }
            if (result.Count == maximumPeriods) throw new HealthHistoryTooLargeException();
            result.Add(new(interval.Start, interval.End, state, result.Count > 0));
        }
        return result;
    }

    internal static IReadOnlyList<PublicHealthDay> ToDays(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<ServiceHealthInterval> intervals, BrowserTime? browserTime = null)
    {
        browserTime ??= new(TimeZoneInfo.Utc);
        List<PublicHealthDay> days = new(91);
        int position = 0;
        for (DateTimeOffset start = from; start < to;)
        {
            DateTimeOffset nextMidnight = browserTime.StartOfDay(browserTime.Day(start).AddDays(1));
            DateTimeOffset end = nextMidnight < to ? nextMidnight : to;
            long healthy = 0, degraded = 0, unhealthy = 0, unknown = 0;
            while (position < intervals.Count && intervals[position].End <= start) position++;
            for (int i = position; i < intervals.Count && intervals[i].Start < end; i++)
            {
                ServiceHealthInterval item = intervals[i];
                DateTimeOffset segmentStart = item.Start > start ? item.Start : start;
                DateTimeOffset segmentEnd = item.End < end ? item.End : end;
                if (segmentEnd <= segmentStart) continue;
                long ticks = (segmentEnd - segmentStart).Ticks;
                switch (item.State)
                {
                    case ServiceHealthState.Healthy: healthy += ticks; break;
                    case ServiceHealthState.Degraded: degraded += ticks; break;
                    case ServiceHealthState.Unhealthy: unhealthy += ticks; break;
                    default: unknown += ticks; break;
                }
            }
            long total = (end - start).Ticks;
            long known = healthy + degraded + unhealthy;
            // Missing intervals are unknown, not healthy or downtime.
            if (known + unknown < total) unknown = total - known;
            string state = unhealthy > 0 ? "Unhealthy" : degraded > 0 ? "Degraded" : unknown > 0 || known == 0 ? "Unknown" : "Healthy";
            days.Add(new(start, end, state, known == 0 ? null : healthy / (double)known, known / (double)total));
            start = end;
        }
        return days;
    }

}
