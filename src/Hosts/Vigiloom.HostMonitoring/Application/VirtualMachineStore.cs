using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class VirtualMachineStore
{
    // The receipt transaction holds the Agent lock. Keep the timestamp even when a provider disappears.
    internal static async Task WriteAsync(HostMonitoringDbContext db, Guid agentId, VmBatch batch,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        DateTimeOffset at = batch.EnqueuedAt;
        byte[]? snapshot = batch.Provider == Hypervisor.None ? null : payload.ToArray();
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @snapshot varbinary(max) = CONVERT(varbinary(max), {snapshot});
            IF EXISTS (SELECT 1 FROM agent.VmInventories WHERE AgentId = {agentId})
                UPDATE agent.VmInventories SET [At] = {at}, Snapshot = @snapshot
                WHERE AgentId = {agentId} AND [At] < {at};
            ELSE
                INSERT INTO agent.VmInventories (AgentId, [At], Snapshot) VALUES ({agentId}, {at}, @snapshot);
            """, token);
    }
}
