using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Confirms a conservative history boundary after a device publication commits.</summary>
public static class DevicePublicationPeriod
{
    public static async Task<byte[]?> ConfirmAsync(IDbContextFactory<ResourcesDbContext> contexts, Guid id, byte[] publishedVersion,
        ILogger? logger, CancellationToken token)
    {
        try
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            if (!await PublicationMutationLock.TryAcquireAsync(db, token)) return null;
            Device? row = await db.Devices.SingleOrDefaultAsync(x => x.Id == id, token);
            if (row is null || row.IsArchived || !row.IsPublic || row.PublicSince != Device.PendingPublicSince ||
                !row.Version.AsSpan().SequenceEqual(publishedVersion)) return null;
            DateTimeOffset afterCommit = await db.Database.SqlQueryRaw<DateTimeOffset>(
                "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            row.ConfirmPublicSince(afterCommit);
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            return row.Version;
        }
        catch (DbUpdateConcurrencyException) { return null; }
        catch (Exception ex) when (ex is DbException or DbUpdateException && !token.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Unable to confirm the public history period for device {DeviceId}", id);
            return null;
        }
    }
}
