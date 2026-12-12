using Vigiloom.Contracts.Agent;
using Microsoft.EntityFrameworkCore;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

public sealed class HostReceiverMonitoring(IDbContextFactory<HostMonitoringDbContext> contexts) : IAgentReceiverMonitoring
{
    public async Task<DateTimeOffset?> LastCommittedBatchAsync(CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset? retained = await db.ReceivedBatches.AsNoTracking().Where(x => !EF.Property<bool>(x, "PendingDelivery"))
            .MaxAsync(x => (DateTimeOffset?)x.ReceivedAt, token);
        DateTimeOffset? cleaned = await db.InboxStates.AsNoTracking().MaxAsync(x => x.LastBatchReceivedAt, token);
        return retained is null || cleaned > retained ? cleaned : retained;
    }
}
