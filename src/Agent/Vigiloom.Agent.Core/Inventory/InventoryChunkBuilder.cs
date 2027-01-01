using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Core.Inventory;

/// <summary>Builds immutable, bounded transport batches for one already-collected source snapshot.</summary>
public static class InventoryChunkBuilder
{
    // Leave room for metadata and JSON encoding outside the items array.
    private const int TargetBytes = 768 * 1024;
    private const int MaximumSingleEntryBytes = 900 * 1024;

    public static IReadOnlyList<QueuedBatch> Build(Guid snapshotId, long generation, InventorySource source,
        DateTimeOffset observedAt, DateTimeOffset enqueuedAt, InventoryOutcome outcome, IReadOnlyList<InventoryEntry> entries, InventoryPartialReason? partialReason = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > InventoryChunkCodec.MaximumSnapshotItems) throw new ArgumentOutOfRangeException(nameof(entries));
        List<IReadOnlyList<InventoryEntry>> chunks = new();
        List<InventoryEntry> current = new(InventoryChunkCodec.MaximumItemsPerChunk);
        HashSet<string>? keys = new(StringComparer.Ordinal);
        int size = 2; // JSON array brackets.
        long completedBytes = 0;
        int memberCount = 0;
        bool hasSourcePackage = false;
        bool hasWindowsRelease = false;
        bool hasWindowsInstallationType = false;
        bool hasWindowsRelationships = false;
        bool hasProcessUsage = false;
        foreach (InventoryEntry? item in entries)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key))
                throw new ArgumentException("Inventory keys must be present and unique within the source.", nameof(entries));
            hasSourcePackage |= item.SourcePackageName is not null || item.SourcePackageVersion is not null;
            hasProcessUsage |= item.Usage is not null;
            hasWindowsRelease |= item.WindowsEdition is not null || item.WindowsRelease is not null || item.WindowsBuild is not null || item.WindowsRevision is not null;
            hasWindowsInstallationType |= item.WindowsInstallationType is not null;
            hasWindowsRelationships |= item.UpdateServerSelection is not null || item.UpdateServiceId is not null || item.UpdateSupersededIds is not null;
            memberCount += item.MemberCount;
            if (memberCount > InventoryChunkCodec.MaximumSnapshotMembers)
                throw new ArgumentException("Inventory snapshot has too many group members.", nameof(entries));
            int measured = InventoryDigest.MeasureEntry(item);
            if (measured > MaximumSingleEntryBytes) throw new ArgumentException("One inventory entry exceeds the chunk limit.", nameof(entries));
            int nextSize = size + measured + (current.Count == 0 ? 0 : 1);
            if (current.Count > 0 && (current.Count == InventoryChunkCodec.MaximumItemsPerChunk || nextSize > TargetBytes))
            {
                if (chunks.Count >= InventoryChunkCodec.MaximumChunks - 1)
                    throw new ArgumentException("Too many inventory chunks.", nameof(entries));
                completedBytes += size;
                chunks.Add(current.ToArray());
                current.Clear();
                size = 2;
            }
            size += measured + (current.Count == 0 ? 0 : 1);
            if (completedBytes + size > InventoryChunkCodec.MaximumSnapshotBytes)
                throw new ArgumentException("Inventory snapshot exceeds its size limit.", nameof(entries));
            current.Add(item);
        }
        if (current.Count > 0 || chunks.Count == 0) chunks.Add(current.ToArray());
        if (chunks.Count > InventoryChunkCodec.MaximumChunks) throw new ArgumentException("Too many inventory chunks.", nameof(entries));
        (int Bytes, byte[] Digest)[] measurements = chunks.Select(InventoryDigest.MeasureChunk).ToArray();
        long totalBytes = measurements.Sum(value => (long)value.Bytes);
        if (totalBytes > InventoryChunkCodec.MaximumSnapshotBytes) throw new ArgumentException("Inventory snapshot exceeds its size limit.", nameof(entries));
        byte[] digest = InventoryDigest.Combine(measurements.Select(value => value.Digest).ToArray());
        List<QueuedBatch> result = new(chunks.Count);
        for (int index = 0; index < chunks.Count; index++)
        {
            Guid batchId = Guid.CreateVersion7();
            int schema = source == InventorySource.LinuxRpm && entries.Count != 0 && entries[0].RpmUpdates is not null ? InventoryChunkCodec.RpmUpdateSchemaVersion :
                source == InventorySource.WindowsUpdate && hasWindowsRelationships ? InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion :
                source == InventorySource.WindowsUpdate || source == InventorySource.HostSystem && hasWindowsInstallationType ? InventoryChunkCodec.WindowsUpdateSchemaVersion :
                source == InventorySource.LinuxDpkg && hasSourcePackage ? InventoryChunkCodec.DpkgSourceSchemaVersion :
                source == InventorySource.HostSystem && hasWindowsRelease ? InventoryChunkCodec.WindowsReleaseSchemaVersion :
                source == InventorySource.HostProcesses && hasProcessUsage ? InventoryChunkCodec.ProcessUsageSchemaVersion :
                source > InventorySource.HostVolumes ? InventoryChunkCodec.ProcessSchemaVersion : InventoryChunkCodec.SchemaVersion;
            InventoryChunk chunk = new(schema, batchId, enqueuedAt, snapshotId, generation, source,
                observedAt, outcome, index, chunks.Count, entries.Count, totalBytes, digest, chunks[index], partialReason);
            byte[] bytes = InventoryChunkCodec.Serialize(chunk);
            result.Add(new(batchId, enqueuedAt, Math.Max(1, chunks[index].Count), bytes));
        }
        return result;
    }
}
