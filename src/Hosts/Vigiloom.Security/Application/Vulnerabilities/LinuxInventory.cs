using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal enum LinuxInventoryStatus { Ready, Missing, Incomplete, Stale, Unsupported, Invalid }
internal sealed record LinuxInventoryEvidence(LinuxInventoryStatus Status, string? Ecosystem = null,
    Guid? HostSnapshotId = null, Guid? PackageSnapshotId = null, IReadOnlyList<InventoryEntry>? Packages = null);

/// <summary>Loads verified current inventory for the resolved Agent. Identity and generations must be rechecked when publishing findings.</summary>
internal static class LinuxInventory
{
    internal static async Task<LinuxInventoryEvidence> LoadAsync(SecurityAnalysisDbContext db, InventoryOwner owner,
        DateTimeOffset now, TimeSpan maximumAge, CancellationToken token, bool debian = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.AgentId == Guid.Empty || owner.DeviceId == Guid.Empty || owner.DeviceGeneration < 0 || maximumAge <= TimeSpan.Zero || maximumAge > TimeSpan.FromDays(30))
            throw new ArgumentException("A resolved Agent and bounded inventory age are required.");
        (LinuxInventoryStatus Status, InventorySnapshot? Snapshot, InventoryChunk[]? Chunks) host = await LoadSourceAsync(db, owner, InventorySource.HostSystem, now, maximumAge, token);
        if (host.Status != LinuxInventoryStatus.Ready) return new(host.Status);
        InventoryEntry[] entries = host.Chunks!.SelectMany(c => c.Items).ToArray();
        if (entries.Length != 1) return new(LinuxInventoryStatus.Invalid);
        InventoryEntry? system = entries[0];
        if (!string.Equals(system.OperatingSystemFamily, "Linux", StringComparison.Ordinal) ||
            !string.Equals(system.DistributionId, debian ? "debian" : "ubuntu", StringComparison.Ordinal)) return new(LinuxInventoryStatus.Unsupported);
        string? ecosystem = debian ? DebianRelease.TrackerRelease(system.DistributionVersion) : UbuntuRelease.Ecosystem(system.DistributionVersion);
        if (ecosystem is null) return new(LinuxInventoryStatus.Unsupported);
        (LinuxInventoryStatus Status, InventorySnapshot? Snapshot, InventoryChunk[]? Chunks) dpkg = await LoadSourceAsync(db, owner, InventorySource.LinuxDpkg, now, maximumAge, token);
        if (dpkg.Status != LinuxInventoryStatus.Ready) return new(dpkg.Status);
        if (dpkg.Snapshot!.SchemaVersion != InventoryChunkCodec.DpkgSourceSchemaVersion) return new(LinuxInventoryStatus.Incomplete);
        return new(LinuxInventoryStatus.Ready, ecosystem,
            host.Snapshot!.SnapshotId, dpkg.Snapshot.SnapshotId, dpkg.Chunks!.SelectMany(c => c.Items).ToArray());

    }

    internal static async Task<(LinuxInventoryStatus Status, InventorySnapshot? Snapshot, InventoryChunk[]? Chunks)> LoadSourceAsync(
        SecurityAnalysisDbContext db, InventoryOwner owner, InventorySource source, DateTimeOffset now, TimeSpan maximumAge, CancellationToken token)
    {
        InventorySourceState? state = await db.InventorySources.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == owner.AgentId && x.DeviceId == owner.DeviceId &&
            x.DeviceGeneration == owner.DeviceGeneration && x.Source == source, token);
        if (state?.CurrentGeneration is not long generation) return (LinuxInventoryStatus.Missing, null, null);
        if (state.LastStatus != InventorySnapshotStatus.Complete || state.LastOutcome != InventoryOutcome.Complete)
            return (LinuxInventoryStatus.Incomplete, null, null);
        InventorySnapshot? snapshot = await db.InventorySnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == owner.AgentId && x.Source == source &&
            x.Generation == generation && x.DeviceId == owner.DeviceId && x.DeviceGeneration == owner.DeviceGeneration, token);
        if (snapshot is null || snapshot.Status != InventorySnapshotStatus.Complete || snapshot.Outcome != InventoryOutcome.Complete)
            return (LinuxInventoryStatus.Incomplete, null, null);
        if (snapshot.ObservedAt > now.AddMinutes(5) || snapshot.ObservedAt < now.Subtract(maximumAge))
            return (LinuxInventoryStatus.Stale, null, null);
        List<InventoryChunk> chunks = new(snapshot.ChunkCount);
        IAsyncEnumerable<byte[]> payloads = db.InventoryChunks.AsNoTracking().Where(x => x.AgentId == owner.AgentId && x.Source == source && x.Generation == generation)
            .OrderBy(x => x.ChunkIndex).Select(x => x.Payload).AsAsyncEnumerable();
        await foreach (byte[]? payload in payloads.WithCancellation(token))
        {
            if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? chunk) || !InventoryManifest.Matches(snapshot, owner, chunk!))
                return (LinuxInventoryStatus.Invalid, null, null);
            chunks.Add(chunk!);
        }
        return SnapshotVerification.IsComplete(chunks) ? (LinuxInventoryStatus.Ready, snapshot, chunks.ToArray()) :
            (LinuxInventoryStatus.Invalid, null, null);
    }
}
