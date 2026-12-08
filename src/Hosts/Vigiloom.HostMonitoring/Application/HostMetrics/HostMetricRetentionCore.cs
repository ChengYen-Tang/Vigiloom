using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
        HostMetricRetentionSetting? policy = await db.Set<HostMetricRetentionSetting>().FromSqlRaw("SELECT * FROM [agent].[HostMetricRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset rawCutoff = now.AddDays(-policy.RawDays);
        DateTimeOffset rollupCutoff = now.AddDays(-policy.RollupDays);
        IQueryable<long> sampleIds = HostMetricRetentionEligibility.Samples(db, rawCutoff)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
        int removedSamples = await db.Set<HostMetric>().Where(x => sampleIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        int removedRollups = 0;
        if (removedSamples < BatchSize)
        {
            IQueryable<long> rollupIds = HostMetricRetentionEligibility.Rollups(db, rollupCutoff)
                .OrderBy(x => x.WindowStart).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            removedRollups = await db.Set<HostMetricRollup>().Where(x => rollupIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        await tx.CommitAsync(token);
        return (removedSamples, removedRollups);
    }
}
