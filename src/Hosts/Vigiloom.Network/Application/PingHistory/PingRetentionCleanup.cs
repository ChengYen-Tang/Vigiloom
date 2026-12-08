using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.PingHistory;

/// <summary>Removes expired Ping samples and rollups without discarding samples awaiting aggregation.</summary>
public sealed class PingRetentionCleanup(IDbContextFactory<NetworkDbContext> contexts, PingSettings settings)
{
    private const int BatchSize = 500;

    public async Task<(long Samples, long Rollups)> RunAsync(CancellationToken token)
    {
        await settings.EnsureAsync(token);
        long samples = 0, rollups = 0;
        while (true)
        {
            await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            Domain.PingSetting? policy = await db.PingSettings.FromSqlRaw("SELECT * FROM [network].[PingSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Name] = N'central'").SingleAsync(token);
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            DateTimeOffset sampleCutoff = now.AddDays(-policy.RawRetentionDays);
            DateTimeOffset rollupCutoff = now.AddDays(-policy.RollupRetentionDays);
            IQueryable<long> sampleIds = PingRetentionEligibility.Samples(db, sampleCutoff)
                .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            int removedSamples = await db.PingSamples.Where(x => sampleIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            IQueryable<long> rollupIds = PingRetentionEligibility.Rollups(db, rollupCutoff)
                .OrderBy(x => x.WindowStart).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            int removedRollups = await db.PingRollups.Where(x => rollupIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            await transaction.CommitAsync(token);
            samples += removedSamples;
            rollups += removedRollups;
            if (removedSamples < BatchSize && removedRollups < BatchSize) return (samples, rollups);
        }
    }
}
