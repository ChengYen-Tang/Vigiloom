using System.Text;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class VirtualMachineStore
{
    // The receipt transaction holds the Agent lock. Keep the timestamp even when a provider disappears.
    internal static async Task WriteAsync(HostMonitoringDbContext db, Guid agentId, VmBatch batch,
        ReadOnlyMemory<byte> payload, DateTimeOffset now, CancellationToken token)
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
        if (batch.Items.Count == 0 || at < now.AddHours(-HostMetricRetention.Hours)) return;
        string json = Encoding.UTF8.GetString(payload.Span);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO agent.VmSamples (AgentId, VmId, [At], CpuPercent, MemoryBytes, ReceiveBytesPerSecond, SendBytesPerSecond)
            SELECT {agentId}, vm.Id, {at}, vm.Cpu, vm.Memory, vm.Rx, vm.Tx
            FROM OPENJSON({json}, '$.items') WITH (
                Id uniqueidentifier '$.id', Cpu float '$.cpuPercent', Memory bigint '$.memoryBytes',
                Rx float '$.receiveBytesPerSecond', Tx float '$.sendBytesPerSecond') vm
            WHERE NOT EXISTS (SELECT 1 FROM agent.VmSamples s
                WHERE s.AgentId = {agentId} AND s.VmId = vm.Id AND s.[At] = {at});
            """, token);
    }
}
