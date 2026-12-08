using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.PingHistory;

/// <summary>Authorized callers query raw samples and five-minute buckets with the same target, location and UTC range.</summary>
public sealed class PingHistoryReader(IDbContextFactory<NetworkDbContext> contexts)
{
    public const int PageSize = 50;
    public const int MaximumOptions = 100;
    public static bool Valid(PingHistoryQuery q) => PingHistoryValidation.Valid(q);

    public async Task<PingHistoryPage> QueryAsync(PingHistoryQuery query, CancellationToken token)
    {
        if (!Valid(query)) throw new ArgumentException("Use a valid device and five-minute-aligned UTC range of at most seven days.");
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Domain.PingSample> samples = db.PingSamples.AsNoTracking().Where(x => x.DeviceId == query.DeviceId && x.OccurredAt >= query.From && x.OccurredAt < query.To);
        IQueryable<Domain.PingRollup> windows = db.PingRollups.AsNoTracking().Where(x => x.DeviceId == query.DeviceId && x.WindowStart >= query.From && x.WindowStart < query.To);
        var options = await samples.Select(x => new { x.Target, x.Location })
            .Union(windows.Select(x => new { x.Target, x.Location }))
            .OrderBy(x => x.Target).ThenBy(x => x.Location).Take(MaximumOptions + 1).ToArrayAsync(token);
        IQueryable<Domain.PingSample> selected = samples.Where(x => x.Target == query.Target && x.Location == query.Location);
        IQueryable<Domain.PingRollup> selectedWindows = windows.Where(x => x.Target == query.Target && x.Location == query.Location);
        long count = await selected.LongCountAsync(token);
        bool pending = await selected.AnyAsync(x => !x.Aggregated, token);
        DateTimeOffset? latestRaw = await selected.MaxAsync(x => (DateTimeOffset?)x.OccurredAt, token);
        IOrderedQueryable<Domain.PingSample> ordered = query.Descending ? selected.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId)
            : selected.OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId);
        PingHistorySample[] rows = await ordered.Skip((query.Page - 1) * PageSize).Take(PageSize)
            .Select(x => new PingHistorySample(x.OccurredAt, x.ReceivedAt, x.Outcome, x.Succeeded, x.LatencyMilliseconds, x.ResolvedAddress)).ToArrayAsync(token);
        PingHistoryBucket[] buckets = await selectedWindows.OrderBy(x => x.WindowStart)
            .Select(x => new PingHistoryBucket(x.WindowStart, x.Attempts, x.Successes, x.Timeouts, x.Unreachable, x.DnsErrors,
                x.PermissionDenied, x.MonitorErrors, x.UnknownFailures, x.Successes == 0 || x.LatencyOverflow ? null : x.LatencySum / x.Successes,
                x.LatencyMin, x.LatencyMax, x.LatencyOverflow, x.LastOccurredAt)).ToArrayAsync(token);
        DateTimeOffset? latestBucket = buckets.Max(x => (DateTimeOffset?)x.LastOccurredAt);
        DateTimeOffset? latest = latestRaw is null ? latestBucket : latestBucket is null || latestRaw > latestBucket ? latestRaw : latestBucket;
        var policy = await db.PingSettings.AsNoTracking().Where(x => x.Name == "central")
            .Select(x => new { x.RawRetentionDays, x.RollupRetentionDays }).SingleOrDefaultAsync(token);
        return new(options.Take(MaximumOptions).Select(x => new PingHistoryOption(x.Target, x.Location)).ToArray(), options.Length > MaximumOptions, rows, query.Page, PageSize, count, buckets, pending, latest,
            policy?.RawRetentionDays ?? 30, policy?.RollupRetentionDays ?? 365);
    }
}
