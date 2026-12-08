using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.SpeedTests;

/// <summary>Removes bounded batches of expired, terminal speed tests under the scheduling lock.</summary>
public sealed class SpeedRetentionCleanup(IDbContextFactory<NetworkDbContext> contexts)
{
    public const int BatchSize = 500;
    public const int MaxBatchesPerRun = 10;

    public async Task<int> RunAsync(CancellationToken token)
    {
        await SpeedDatabase.EnsureAsync(contexts, token);
        int total = 0;
        for (int batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            Domain.SpeedTests.SpeedSetting? settings = await SpeedDatabase.LockAsync(db, token);
            DateTimeOffset now = await SpeedDatabase.NowAsync(db, token);
            DateTimeOffset cutoff = now.AddDays(-settings.RetentionDays);
            DateTimeOffset protectedSince = now.AddHours(-24);
            IQueryable<Guid> candidates = SpeedRetentionEligibility.Apply(db.SpeedRuns, cutoff, protectedSince)
                .OrderBy(x => x.RequestedAt).ThenBy(x => x.RowId).Select(x => x.Id).Take(BatchSize);
            int removed = await db.SpeedRuns.Where(x => candidates.Contains(x.Id)).ExecuteDeleteAsync(token);
            if (removed > 0)
            {
                settings.RetentionDeletedTotal = checked(settings.RetentionDeletedTotal + removed);
                settings.RetentionLastBatchCount = removed;
                settings.RetentionLastBatchAt = now;
                await db.SaveChangesAsync(token);
            }
            await transaction.CommitAsync(token);
            total += removed;
            if (removed < BatchSize) break;
        }
        return total;
    }
}
