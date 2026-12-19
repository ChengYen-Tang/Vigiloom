using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Inventory;

public sealed class InventoryStatusReader : IInventoryStatusReader
{
    public async Task<IReadOnlyList<InventorySourceStatus>> ReadAsync(DbConnection connection, DbTransaction transaction,
        InventoryOwner owner, CancellationToken cancellationToken)
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using SecurityAnalysisDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, cancellationToken);
        return await ReadAsync(db, owner, cancellationToken);
    }

    internal static async Task<IReadOnlyList<InventorySourceStatus>> ReadAsync(SecurityAnalysisDbContext db,
        InventoryOwner owner, CancellationToken cancellationToken, ILogger? logger = null)
    {
        DbTransaction transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool acquired = await InventoryAgentLock.TryAcquireAsync(db.Database.GetDbConnection(), transaction, owner.AgentId, 5000, cancellationToken);
        TimeSpan waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (waited.TotalMilliseconds >= 500)
            logger?.LogWarning("Inventory status lock took {LockMs} ms, acquired {Acquired}.", waited.TotalMilliseconds, acquired);
        if (!acquired) throw new TimeoutException("Inventory status is temporarily busy.");

        // The unique (AgentId, Source, Generation) key resolves the last attempt in the same query.
        return await db.InventorySources.AsNoTracking()
            .Where(x => x.AgentId == owner.AgentId && x.DeviceId == owner.DeviceId && x.DeviceGeneration == owner.DeviceGeneration)
            .OrderBy(x => x.Source)
            .Select(x => new InventorySourceStatus(x.Source, Math.Max(x.ClosedGeneration, x.ActiveGeneration ?? 0),
                x.ActiveGeneration, x.LastAttemptGeneration, x.LastOutcome, (InventoryCompletion?)x.LastStatus, x.LastRejectionReason,
                db.InventorySnapshots.Where(s => s.AgentId == x.AgentId && s.Source == x.Source && s.Generation == x.LastAttemptGeneration)
                    .Select(s => (Guid?)s.SnapshotId).FirstOrDefault()))
            .ToArrayAsync(cancellationToken);
    }
}
