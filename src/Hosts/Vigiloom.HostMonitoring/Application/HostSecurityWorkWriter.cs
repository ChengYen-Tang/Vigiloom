using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

public sealed class HostSecurityWorkWriter(EventOutbox events) : IHostSecurityWorkWriter
{
    public async Task WriteAsync(HostMonitoringDbContext db, HostSecurityBatchReady batch, CancellationToken token) =>
        await events.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), nameof(HostSecurityBatchReady), JsonSerializer.Serialize(batch)), db, token);

    public async Task WriteInventoryAsync(HostMonitoringDbContext db, HostSecurityBatch batch, InventoryChunk chunk, CancellationToken token)
    {
        int source = (int)chunk.Source;
        // The receipt transaction already serializes submissions per Agent. Lock the Outbox row
        // until the new chunk commits so the dispatcher cannot publish a group being extended.
        // An attempted publish may have reached Security even if the publisher schedules a retry.
        // Seek the snapshot first so the update lock is requested only for its delivery IDs.
        Guid[] pending = await db.Database.SqlQuery<Guid>($"""
            SELECT TOP (1) outbox.MessageId AS [Value]
            FROM agent.HostSecurityBatches AS batch
            WITH (FORCESEEK(IX_HostSecurityBatches_AgentId_InventorySnapshotId_InventorySource_InventoryDeliveryId
                (AgentId, InventorySnapshotId, InventorySource)))
            INNER LOOP JOIN scheduling.Outbox AS outbox WITH (UPDLOCK, ROWLOCK, FORCESEEK(IX_Outbox_MessageId (MessageId)))
                ON outbox.MessageId = batch.InventoryDeliveryId
            WHERE batch.AgentId = {batch.AgentId} AND batch.InventorySnapshotId = {chunk.SnapshotId}
              AND batch.InventorySnapshotId IS NOT NULL
              AND batch.InventorySource = {source} AND outbox.State = 0 AND outbox.Attempts = 0
              AND outbox.AvailableAt > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            GROUP BY outbox.MessageId, outbox.AvailableAt
            HAVING COUNT_BIG(*) < {HostInventoryDelivery.MaximumChunks}
            ORDER BY outbox.AvailableAt
            """).ToArrayAsync(token);
        Guid deliveryId = pending.Length == 1 ? pending[0] : Guid.CreateVersion7();
        batch.InventorySnapshotId = chunk.SnapshotId;
        batch.InventorySource = source;
        batch.InventoryDeliveryId = deliveryId;
        if (pending.Length == 0)
        {
            HostInventoryDelivery reference = new(batch.AgentId, batch.DeviceId, batch.DeviceGeneration);
            await events.WriteAsync(new ServiceEvent(deliveryId, nameof(HostInventoryDelivery), JsonSerializer.Serialize(reference)), db, token, delaySeconds: 5);
        }
    }

    public async Task WriteStartAsync(HostMonitoringDbContext db, YaraScanStarted started, CancellationToken token) =>
        await events.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), nameof(YaraScanStarted), JsonSerializer.Serialize(started)), db, token);
}
