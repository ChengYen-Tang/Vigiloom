using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Operations;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Only ask Operations about expired markers. Security work can keep a log alive beyond its cutoff.</summary>
public sealed class HostLogIdentityCleanup(IDbContextFactory<HostMonitoringDbContext> contexts, IHostLogIdentities operations)
{
    public async Task<int> RunAsync(DateTimeOffset cutoff, CancellationToken token)
    {
        int total = 0;
        HostLogMessageId? cursor = null;
        while (true)
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            IQueryable<HostLogMessageId> query = db.HostLogMessageIds.AsNoTracking().Where(x => x.ReceivedAt < cutoff);
            if (cursor is not null)
                query = query.Where(x => x.ReceivedAt > cursor.ReceivedAt || x.ReceivedAt == cursor.ReceivedAt &&
                    (x.AgentId.CompareTo(cursor.AgentId) > 0 || x.AgentId == cursor.AgentId && x.MessageId.CompareTo(cursor.MessageId) > 0));
            HostLogMessageId[] page = await query.OrderBy(x => x.ReceivedAt).ThenBy(x => x.AgentId).ThenBy(x => x.MessageId)
                .Take(HostLogReadRequest.IdentityPageSize).ToArrayAsync(token);
            if (page.Length == 0) return total;
            ILookup<Guid, HostLogMessageId> groups = page.ToLookup(x => x.AgentId);
            Guid[] agents = groups.Select(group => group.Key).ToArray();
            HashSet<Guid> pending = await db.ReceivedBatches
                .Where(x => EF.Property<bool>(x, "PendingDelivery") && agents.Contains(x.AgentId))
                .Select(x => x.AgentId).Distinct().ToHashSetAsync(token);
            foreach (IGrouping<Guid, HostLogMessageId> group in groups)
            {
                Guid agentId = group.Key;
                if (pending.Contains(agentId)) continue;
                Guid[] ids = group.Select(x => x.MessageId).ToArray();
                IReadOnlyCollection<Guid> existing = await operations.ExistingAsync(agentId, ids, token);
                Guid[] obsolete = ids.Except(existing).ToArray();
                if (obsolete.Length == 0) continue;

                // The page snapshot can become stale during the network call. Recheck under the receipt lock.
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await AgentDeviceLock.AcquireReceiptAsync(db, agentId, token);
                if (!await PendingAsync(db, agentId, token))
                    total += await db.HostLogMessageIds.Where(x => x.AgentId == agentId && x.ReceivedAt < cutoff &&
                        EF.Parameter(obsolete).Contains(x.MessageId)).ExecuteDeleteAsync(token);
                await transaction.CommitAsync(token);
            }
            if (page.Length < HostLogReadRequest.IdentityPageSize) return total;
            cursor = page[^1];
        }
    }

    private static Task<bool> PendingAsync(HostMonitoringDbContext db, Guid agentId, CancellationToken token) =>
        db.ReceivedBatches.AnyAsync(x => x.AgentId == agentId && EF.Property<bool>(x, "PendingDelivery"), token);
}
