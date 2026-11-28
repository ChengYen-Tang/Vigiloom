using Microsoft.EntityFrameworkCore;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

public sealed record AgentReceiverSnapshot(DateTimeOffset? LastCommittedBatchAt);
public interface IAgentReceiverMonitoring
{
    Task<DateTimeOffset?> LastCommittedBatchAsync(CancellationToken token);
}

/// <summary>Only reports committed receipts; no traffic is an unknown observation.</summary>
public sealed class HostReceiverMonitoring(IDbContextFactory<HostMonitoringDbContext> contexts) : IAgentReceiverMonitoring
{
    public async Task<DateTimeOffset?> LastCommittedBatchAsync(CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        var retained = await db.ReceivedBatches.AsNoTracking().Where(x => !EF.Property<bool>(x, "PendingDelivery"))
            .MaxAsync(x => (DateTimeOffset?)x.ReceivedAt, token);
        var cleaned = await db.InboxStates.AsNoTracking().MaxAsync(x => x.LastBatchReceivedAt, token);
        return retained is null || cleaned > retained ? cleaned : retained;
    }
}
