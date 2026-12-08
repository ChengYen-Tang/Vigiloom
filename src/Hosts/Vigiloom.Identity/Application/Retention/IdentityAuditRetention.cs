using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application.Retention;

/// <summary>Retains the initialization marker independently of ordinary account and credential history.</summary>
public sealed class IdentityAuditRetention : IAuditRetentionSource
{
    public async Task<long> CountAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset cutoff, CancellationToken token)
    {
        await using IdentityAccessDbContext db = await OpenAsync(connection, transaction, token);
        long accounts = await db.AccountAuditEvents.LongCountAsync(x => x.OccurredAt < cutoff && x.Action != "InitialAdministratorCreated", token);
        long credentials = await db.ApiCredentialAuditEvents.LongCountAsync(x => x.OccurredAt < cutoff, token);
        return accounts + credentials;
    }

    public async Task<int> DeleteBatchAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        await using IdentityAccessDbContext db = await OpenAsync(connection, transaction, token);
        IQueryable<long> accountIds = db.AccountAuditEvents.Where(x => x.OccurredAt < cutoff && x.Action != "InitialAdministratorCreated")
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(batchSize);
        int accounts = await db.AccountAuditEvents.Where(x => accountIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        if (accounts == batchSize) return accounts;
        IQueryable<long> credentialIds = db.ApiCredentialAuditEvents.Where(x => x.OccurredAt < cutoff)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - accounts);
        int credentials = await db.ApiCredentialAuditEvents.Where(x => credentialIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
        return accounts + credentials;
    }

    private static async Task<IdentityAccessDbContext> OpenAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        DbContextOptions<IdentityAccessDbContext> options = new DbContextOptionsBuilder<IdentityAccessDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "identity")).Options;
        IdentityAccessDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, token);
        return db;
    }
}
