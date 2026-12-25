using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.PingHistory;

/// <summary>Authorized callers query raw samples and five-minute buckets with the same target, location and UTC range.</summary>
public sealed class PingHistoryReader(IDbContextFactory<NetworkDbContext> contexts)
{
    private sealed record Retention(int RawRetentionDays, int RollupRetentionDays);
    private sealed record SampleSummary(long Count, bool Pending, DateTimeOffset Latest);
    public const int PageSize = 50;
    public const int MaximumOptions = 100;
    public static bool Valid(PingHistoryQuery q) => PingHistoryValidation.Valid(q);

    public Task<PingHistoryPage> QueryAsync(PingHistoryQuery query, CancellationToken token) =>
        ReadAsync(query, null, token);

    internal Task<PingHistoryPage> QueryPublishedAsync(PingHistoryQuery query, DateTimeOffset since, CancellationToken token) =>
        ReadAsync(query, since, token);

    private async Task<PingHistoryPage> ReadAsync(PingHistoryQuery query, DateTimeOffset? publicSince, CancellationToken token)
    {
        if (!Valid(query)) throw new ArgumentException("Use a valid device and five-minute-aligned UTC range of at most seven days.");
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        bool published = publicSince.HasValue;
        DateTimeOffset start = publicSince is { } since && since > query.From ? since : query.From;
        IQueryable<Domain.PingSample> samples = db.PingSamples.AsNoTracking().Where(x => x.DeviceId == query.DeviceId && x.OccurredAt >= start && x.OccurredAt < query.To);
        IQueryable<Domain.PingRollup> windows = db.PingRollups.AsNoTracking().Where(x => x.DeviceId == query.DeviceId && x.WindowStart >= start && x.WindowStart < query.To);
        PingHistoryOption[] options = published ? [] : await samples.Select(x => new { x.Target, x.Location, x.AdapterId })
            .Union(windows.Select(x => new { x.Target, x.Location, x.AdapterId }))
            .OrderBy(x => x.Target).ThenBy(x => x.Location).ThenBy(x => x.AdapterId).Take(MaximumOptions + 1)
            .Select(x => new PingHistoryOption(x.Target, x.Location, x.AdapterId)).ToArrayAsync(token);
        IQueryable<Domain.PingSample> selected = samples.Where(x => x.Location == query.Location);
        IQueryable<Domain.PingRollup> selectedWindows = windows.Where(x => x.Location == query.Location);
        if (query.AdapterId is string adapterId)
        {
            selected = selected.Where(x => x.AdapterId == adapterId);
            selectedWindows = selectedWindows.Where(x => x.AdapterId == adapterId);
        }
        else
        {
            selected = selected.Where(x => x.Target == query.Target);
            selectedWindows = selectedWindows.Where(x => x.Target == query.Target);
        }
        SampleSummary? summary = await selected.GroupBy(x => x.DeviceId)
            .Select(group => new SampleSummary(group.LongCount(), group.Max(x => x.Aggregated ? 0 : 1) == 1,
                group.Max(x => x.OccurredAt))).SingleOrDefaultAsync(token);
        DateTimeOffset? latestRaw = summary?.Latest;
        IOrderedQueryable<Domain.PingSample> ordered = query.Descending ? selected.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId)
            : selected.OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId);
        PingHistorySample[] rows = await ordered.Skip((query.Page - 1) * PageSize).Take(PageSize)
            .Select(x => new PingHistorySample(x.OccurredAt, x.ReceivedAt, x.Outcome, x.Succeeded, x.LatencyMilliseconds, published ? null : x.ResolvedAddress, published ? null : x.Target)).ToArrayAsync(token);
        // Several addresses can share a five-minute window, including both sides of a DHCP change.
        PingHistoryBucket[] buckets = await selectedWindows.GroupBy(x => x.WindowStart).OrderBy(group => group.Key)
            .Select(group => new PingHistoryBucket(group.Key, group.Sum(x => x.Attempts), group.Sum(x => x.Successes),
                group.Sum(x => x.Timeouts), group.Sum(x => x.Unreachable), group.Sum(x => x.DnsErrors),
                group.Sum(x => x.PermissionDenied), group.Sum(x => x.MonitorErrors), group.Sum(x => x.UnknownFailures),
                group.Sum(x => x.Successes) == 0 || group.Any(x => x.LatencyOverflow) ? null : group.Sum(x => x.LatencySum) / group.Sum(x => x.Successes),
                group.Min(x => x.LatencyMin), group.Max(x => x.LatencyMax), group.Any(x => x.LatencyOverflow), group.Max(x => x.LastOccurredAt)))
            .ToArrayAsync(token);
        DateTimeOffset? latestBucket = buckets.Max(x => (DateTimeOffset?)x.LastOccurredAt);
        DateTimeOffset? latest = latestRaw is null ? latestBucket : latestBucket is null || latestRaw > latestBucket ? latestRaw : latestBucket;
        Retention? policy = published ? null : await db.PingSettings.AsNoTracking().Where(x => x.Name == "central")
            .Select(x => new Retention(x.RawRetentionDays, x.RollupRetentionDays)).SingleOrDefaultAsync(token);
        return new(options.Take(MaximumOptions).ToArray(), options.Length > MaximumOptions, rows, query.Page, PageSize, summary?.Count ?? 0, buckets, summary?.Pending ?? false, latest,
            policy?.RawRetentionDays ?? 30, policy?.RollupRetentionDays ?? 365);
    }
}
