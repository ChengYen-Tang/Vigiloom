using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

/// <summary>Reads complete five-minute windows from rollups and clipped windows from raw samples.</summary>
internal static class HostMetricRollupQuery
{
    private static readonly long WindowTicks = TimeSpan.FromMinutes(5).Ticks;

    public static async Task<HostMetricAggregate> AggregateAsync(DbContext db, Guid agentId,
        DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, string source, string? dimension,
        int bucketSeconds, DateTimeOffset anchor, DateTimeOffset cutoff, CancellationToken token)
    {
        bool snapshot = await db.Database.SqlQueryRaw<int>("""
            SELECT CONVERT(int, snapshot_isolation_state) AS [Value]
            FROM sys.databases WHERE database_id = DB_ID()
            """).SingleAsync(token) == 1;
        // Raw samples, summaries, and retention checks must all see the same committed data.
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(
            snapshot ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted, token);
        if (!snapshot)
        {
            await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = tx.GetDbTransaction();
            command.CommandText = """
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                    @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 5000;
                SELECT @result;
                """;
            if (Convert.ToInt32(await command.ExecuteScalarAsync(token)) < 0)
                throw new InvalidOperationException("Could not acquire the host metric history lock.");
        }

        DateTimeOffset startWindow = FloorWindow(from);
        DateTimeOffset endWindow = FloorWindow(until);
        DateTimeOffset fullStart = from == startWindow ? from :
            startWindow.Ticks <= DateTimeOffset.MaxValue.Ticks - WindowTicks ? startWindow.AddTicks(WindowTicks) : until;
        DateTimeOffset fullEnd = endWindow;
        IQueryable<HostMetric> raw = db.Set<HostMetric>().AsNoTracking().Where(x => x.AgentId == agentId && x.Kind == kind &&
            EF.Functions.Collate(x.Source, "Latin1_General_100_BIN2") == source &&
            EF.Functions.DataLength(x.Source) == EF.Functions.DataLength(source) &&
            (dimension == null ? x.Dimension == null : x.Dimension != null &&
                EF.Functions.Collate(x.Dimension, "Latin1_General_100_BIN2") == dimension &&
                EF.Functions.DataLength(x.Dimension) == EF.Functions.DataLength(dimension)));
        IQueryable<HostMetricRollup> rollups = db.Set<HostMetricRollup>().AsNoTracking().Where(x => x.AgentId == agentId && x.Kind == kind &&
            EF.Functions.Collate(x.Source, "Latin1_General_100_BIN2") == source &&
            EF.Functions.DataLength(x.Source) == EF.Functions.DataLength(source) &&
            (dimension == null ? x.Dimension == null : x.Dimension != null &&
                EF.Functions.Collate(x.Dimension, "Latin1_General_100_BIN2") == dimension &&
                EF.Functions.DataLength(x.Dimension) == EF.Functions.DataLength(dimension)));

        if (bucketSeconds % 300 != 0)
        {
            // Five-minute summaries cannot be split accurately into arbitrary bucket sizes.
            DateTimeOffset lastWindow = FloorWindow(until.AddTicks(-1));
            DateTimeOffset end = lastWindow.Ticks <= DateTimeOffset.MaxValue.Ticks - WindowTicks
                ? lastWindow.AddTicks(WindowTicks) : DateTimeOffset.MaxValue;
            // The oldest bucket may straddle the cutoff and have expired raw samples.
            DateTimeOffset comparableStart = startWindow < cutoff ? fullStart : startWindow;
            long expected = await rollups.Where(x => x.WindowStart >= comparableStart && x.WindowStart <= lastWindow)
                .SumAsync(x => (long?)x.Count, token) ?? 0;
            long available = await raw.LongCountAsync(x => x.Aggregated && x.OccurredAt >= comparableStart && x.OccurredAt < end, token);
            if (available < expected)
            {
                await tx.CommitAsync(token);
                return new(agentId, source, dimension, bucketSeconds, []) { HasIncompleteBuckets = true };
            }
            var rows = await raw.Where(x => x.OccurredAt >= from && x.OccurredAt < until)
                .GroupBy(x => EF.Functions.DateDiffSecond(anchor, x.OccurredAt) / bucketSeconds)
                .Select(g => new { Bucket = g.Key, Last = g.Max(x => x.OccurredAt), Min = g.Min(x => x.Value),
                    Max = g.Max(x => x.Value), Average = g.Average(x => x.Value), Count = g.LongCount() })
                .OrderBy(x => x.Bucket).ToArrayAsync(token);
            HostMetricBucket[] rawBuckets = rows.Select(x => new HostMetricBucket(anchor.AddSeconds((long)x.Bucket * bucketSeconds),
                x.Last, x.Min, x.Max, x.Average, x.Count)).ToArray();
            await tx.CommitAsync(token);
            return new(agentId, source, dimension, bucketSeconds, rawBuckets);
        }

        var rawRows = await raw.Where(x => x.OccurredAt >= from && x.OccurredAt < until &&
                (!x.Aggregated || x.OccurredAt < fullStart || x.OccurredAt >= fullEnd))
            .GroupBy(x => EF.Functions.DateDiffSecond(anchor, x.OccurredAt) / bucketSeconds)
            .Select(g => new { Bucket = g.Key, Last = g.Max(x => x.OccurredAt), Min = g.Min(x => x.Value),
                Max = g.Max(x => x.Value), Sum = g.Sum(x => x.Value), Count = g.LongCount() }).ToArrayAsync(token);
        var rollupRows = await rollups.Where(x => x.WindowStart >= fullStart && x.WindowStart < fullEnd)
            .GroupBy(x => EF.Functions.DateDiffSecond(anchor, x.WindowStart) / bucketSeconds)
            .Select(g => new { Bucket = g.Key, Last = g.Max(x => x.LastOccurredAt), Min = g.Min(x => x.Minimum),
                Max = g.Max(x => x.Maximum), Sum = g.Sum(x => x.Sum), Count = g.Sum(x => x.Count) }).ToArrayAsync(token);

        // If an edge window has lost any aggregated raw samples, it cannot be sliced accurately.
        HashSet<DateTimeOffset> edgeWindows = new();
        if (from != startWindow) edgeWindows.Add(startWindow);
        if (until != endWindow) edgeWindows.Add(endWindow);
        HashSet<int>? incomplete = new();
        foreach (DateTimeOffset edge in edgeWindows)
        {
            if (edge < cutoff) continue;
            long? rollup = await rollups.Where(x => x.WindowStart == edge).Select(x => (long?)x.Count).SingleOrDefaultAsync(token);
            if (rollup is null) continue;
            DateTimeOffset edgeEnd = edge.Ticks <= DateTimeOffset.MaxValue.Ticks - WindowTicks ? edge.AddTicks(WindowTicks) : DateTimeOffset.MaxValue;
            long remaining = await raw.LongCountAsync(x => x.Aggregated && x.OccurredAt >= edge && x.OccurredAt < edgeEnd, token);
            if (remaining < rollup.Value)
                incomplete.Add((int)((edge.ToUnixTimeSeconds() - anchor.ToUnixTimeSeconds()) / bucketSeconds));
        }

        HostMetricBucket[] buckets = rawRows.Concat(rollupRows).GroupBy(x => x.Bucket).Where(g => !incomplete.Contains(g.Key))
            .OrderBy(g => g.Key).Select(g =>
            {
                long count = g.Sum(x => x.Count);
                return new HostMetricBucket(anchor.AddSeconds((long)g.Key * bucketSeconds), g.Max(x => x.Last),
                    g.Min(x => x.Min), g.Max(x => x.Max), g.Sum(x => x.Sum) / count, count);
            }).ToArray();
        await tx.CommitAsync(token);
        return new(agentId, source, dimension, bucketSeconds, buckets) { HasIncompleteBuckets = incomplete.Count != 0 };
    }

    private static DateTimeOffset FloorWindow(DateTimeOffset value)
        => new(value.Ticks - value.Ticks % WindowTicks, TimeSpan.Zero);
}
