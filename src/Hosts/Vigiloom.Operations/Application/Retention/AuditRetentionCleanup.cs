using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Retention;

public sealed class AuditRetentionCleanup(IDbContextFactory<OperationsDbContext> contexts, AuditRetentionSettings settings, IEnumerable<IAuditRetentionSource> sources,
    IEnumerable<IBackgroundHistorySource>? backgroundSources = null)
{
    private const int BatchSize = 500;

    public async Task<long> RunAsync(CancellationToken token)
    {
        await settings.EnsureAsync(token);
        long total = 0;
        while (true)
        {
            await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.AuditRetentionSetting? policy = await AuditRetentionSettings.LockAsync(db, token);
            DateTimeOffset cutoff = (await AuditRetentionSettings.NowAsync(db, token)).AddDays(-policy.Days);
            // Finish service calls before taking the LINE cursor and local Outbox locks.
            int jobsRemoved = 0;
            HashSet<string> coveredDatabases =
                [with(StringComparer.OrdinalIgnoreCase), await BackgroundHistoryRetention.DatabaseAsync(db, token)];
            foreach (IBackgroundHistorySource? source in backgroundSources ?? [])
            {
                BackgroundHistoryResult result = await source.DeleteBatchAsync(cutoff, BatchSize, coveredDatabases, token);
                coveredDatabases.Add(result.Database);
                jobsRemoved = checked(jobsRemoved + (int)result.Count);
            }
            int sourceRemoved = 0;
            foreach (IAuditRetentionSource? source in sources)
                sourceRemoved += await source.DeleteBatchAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), cutoff, BatchSize, token);

            int alertsRemoved = await AlertRetention.DeleteBatchAsync(db, cutoff, BatchSize, token);
            jobsRemoved = checked(jobsRemoved + await BackgroundHistoryRetention.DeleteBatchAsync(db, cutoff, BatchSize, token));
            IQueryable<long> ids = db.AuditEvents.Where(x => x.OccurredAt < cutoff).OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId)
                .Select(x => x.RowId).Take(BatchSize);
            int removed = await db.AuditEvents.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
            await tx.CommitAsync(token);
            total += removed + alertsRemoved + jobsRemoved + sourceRemoved;
            if (removed < BatchSize && alertsRemoved < BatchSize && jobsRemoved < BatchSize && sourceRemoved < BatchSize) return total;
        }
    }
}
