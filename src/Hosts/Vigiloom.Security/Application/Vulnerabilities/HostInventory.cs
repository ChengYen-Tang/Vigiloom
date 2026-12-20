using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed record HostInventoryEvidence(InventoryEntry Host, Guid SnapshotId, DateTimeOffset ObservedAt, long Generation);

/// <summary>Loads the current, verified host snapshot for a resolved Agent owner.</summary>
internal static class HostInventory
{
    internal static async Task<HostInventoryEvidence?> LoadAsync(SecurityAnalysisDbContext db, InventoryOwner owner,
        DateTimeOffset now, TimeSpan maximumAge, CancellationToken token)
    {
        InventorySourceState? state = await db.InventorySources.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == owner.AgentId && x.DeviceId == owner.DeviceId &&
            x.DeviceGeneration == owner.DeviceGeneration && x.Source == InventorySource.HostSystem, token);
        if (state?.CurrentGeneration is not { } generation || state.LastStatus != InventorySnapshotStatus.Complete || state.LastOutcome != InventoryOutcome.Complete)
            return null;
        InventorySnapshot? snapshot = await db.InventorySnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == owner.AgentId && x.DeviceId == owner.DeviceId &&
            x.DeviceGeneration == owner.DeviceGeneration && x.Source == InventorySource.HostSystem && x.Generation == generation &&
            x.Status == InventorySnapshotStatus.Complete && x.Outcome == InventoryOutcome.Complete, token);
        if (snapshot is null || snapshot.ChunkCount != 1 || snapshot.ObservedAt > now.AddMinutes(5) || snapshot.ObservedAt < now.Subtract(maximumAge)) return null;
        byte[]? data = await db.InventoryChunks.AsNoTracking().Where(x => x.AgentId == owner.AgentId && x.Source == InventorySource.HostSystem &&
            x.Generation == generation && x.ChunkIndex == 0).Select(x => x.Payload).SingleOrDefaultAsync(token);
        if (data is null || !InventoryChunkCodec.TryRead(data, out InventoryChunk? chunk) || chunk!.ChunkIndex != 0 ||
            !InventoryManifest.Matches(snapshot, owner, chunk) || !SnapshotVerification.IsComplete([chunk]) ||
            chunk.Items.Count != 1 || chunk.Items[0].OperatingSystemFamily is null) return null;
        return new(chunk.Items[0], snapshot.SnapshotId, snapshot.ObservedAt, generation);
    }
}
