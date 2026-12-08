using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricRetentionCore
{
    internal const int BatchSize = 500;
    internal static async Task<(int Samples, int Rollups)> RunBatchAsync(DbContext db, CancellationToken token)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token)) < 0) return (0, 0);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset cutoff = now.AddHours(-HostMetricRetention.Hours);
        IQueryable<HostMetric> expired = db.Set<HostMetric>().Where(x => x.OccurredAt < cutoff);
        IQueryable<long> sampleIds = expired.Where(x => x.Aggregated)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
        int removedSamples = await expired.Where(x => sampleIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        if (removedSamples < BatchSize)
        {
            IQueryable<long> unaggregated = expired.Where(x => !x.Aggregated).OrderBy(x => x.RowId)
                .Select(x => x.RowId).Take(BatchSize - removedSamples);
            removedSamples += await expired.Where(x => unaggregated.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        // Queries can read retained raw samples for a bucket crossing the cutoff.
        IQueryable<long> rollupIds = db.Set<HostMetricRollup>().Where(x => x.WindowStart < cutoff)
            .OrderBy(x => x.WindowStart).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
        int removedRollups = await db.Set<HostMetricRollup>().Where(x => rollupIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        await tx.CommitAsync(token);
        return (removedSamples, removedRollups);
    }
}
