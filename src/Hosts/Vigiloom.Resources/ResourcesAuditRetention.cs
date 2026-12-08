using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Resources.Application.Retention;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources;

internal sealed class ResourcesAuditRetention(IDbContextFactory<ResourcesDbContext> contexts, DeviceAuditRetention retention)
{
    internal async Task<long> CountAsync(AuditRetentionRequest request, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        long count = await retention.CountAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), request.Cutoff, token);
        await transaction.CommitAsync(token);
        return count;
    }

    internal async Task<int> DeleteAsync(AuditRetentionRequest request, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        int count = await retention.DeleteBatchAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), request.Cutoff, request.BatchSize, token);
        await transaction.CommitAsync(token);
        return count;
    }
}
