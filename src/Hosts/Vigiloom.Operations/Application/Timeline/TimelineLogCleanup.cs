using Microsoft.EntityFrameworkCore;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Timeline;

/// <summary>Removes local log summaries once their corresponding retained logs are deleted.</summary>
public sealed class TimelineLogCleanup(IDbContextFactory<OperationsDbContext> contexts)
{
    private sealed record BatchResult(int Removed, bool HasMore);

    public async Task<int> RunHealthBatchAsync(int retentionDays, CancellationToken token)
        => await RunServiceBatchAsync("service-health", retentionDays, token);

    public async Task<int> RunTraceBatchAsync(int retentionDays, CancellationToken token)
        => await RunServiceBatchAsync("service-trace", retentionDays, token);

    private async Task<int> RunServiceBatchAsync(string source, int retentionDays, CancellationToken token)
    {
        if (retentionDays is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(retentionDays));
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Database.ExecuteSqlAsync($"DELETE TOP (500) FROM [operations].[TimelineRecords] WHERE [Source] = {source} AND [Time] < DATEADD(day, {-retentionDays}, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))", token);
    }
    public async Task<long> RunAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        // Discover orphans once without taking update locks across the timeline. A concurrent log
        // insert can race the joins, so recheck the source in each short, independent delete.
        // Keep only keys in a connection-local table. Each batch gets its own timeout and commit.
        await db.Database.OpenConnectionAsync(token);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE #OrphanSummaries (RowId bigint PRIMARY KEY);
            INSERT #OrphanSummaries (RowId)
            SELECT t.RowId
            FROM operations.TimelineRecords t
            LEFT JOIN logs.HostLogs h ON t.Source = 'host-log' AND h.RowId = t.LocalLogRowId
            LEFT JOIN logs.LogRecords s ON t.Source = 'service-log' AND s.RowId = t.LocalLogRowId
            WHERE t.LocalLogRowId IS NOT NULL AND t.Source IN ('host-log', 'service-log')
                AND h.RowId IS NULL AND s.RowId IS NULL;
            """, token);

        long total = 0;
        while (true)
        {
            BatchResult[] results = await db.Database.SqlQueryRaw<BatchResult>("""
                DECLARE @batch TABLE (RowId bigint PRIMARY KEY);
                DELETE TOP (500) FROM #OrphanSummaries OUTPUT deleted.RowId INTO @batch;
                DECLARE @checked int = @@ROWCOUNT;
                DELETE t FROM operations.TimelineRecords t
                JOIN @batch b ON b.RowId = t.RowId
                WHERE t.LocalLogRowId IS NOT NULL AND
                    ((t.Source = 'host-log' AND NOT EXISTS (SELECT 1 FROM logs.HostLogs h WHERE h.RowId = t.LocalLogRowId)) OR
                     (t.Source = 'service-log' AND NOT EXISTS (SELECT 1 FROM logs.LogRecords s WHERE s.RowId = t.LocalLogRowId)));
                DECLARE @removed int = @@ROWCOUNT;
                IF @checked < 500 DROP TABLE #OrphanSummaries;
                SELECT @removed AS Removed, CAST(CASE WHEN @checked = 500 THEN 1 ELSE 0 END AS bit) AS HasMore;
                """).ToArrayAsync(token);
            BatchResult batch = results.Single();
            total += batch.Removed;
            if (!batch.HasMore) return total;
        }
    }
}
