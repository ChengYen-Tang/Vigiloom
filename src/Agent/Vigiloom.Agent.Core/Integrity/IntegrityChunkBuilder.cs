using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Agent.Core.Integrity;

/// <summary>Builds immutable bounded batches for one observed scope generation.</summary>
public static class IntegrityChunkBuilder
{
    private const int TargetBytes = 768 * 1024;
    private const int MaximumSingleEntryBytes = 900 * 1024;

    public static IReadOnlyList<QueuedBatch> Build(Guid scopeId, long scopeRevision, Guid snapshotId, long generation,
        DateTimeOffset observedAt, DateTimeOffset enqueuedAt, IntegrityScanOutcome outcome, IReadOnlyList<IntegrityItem> entries,
        bool coverageGap = false, IntegrityPartialReason? partialReason = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > IntegrityChunkCodec.MaximumSnapshotItems) throw new ArgumentOutOfRangeException(nameof(entries));
        List<IReadOnlyList<IntegrityItem>> chunks = new();
        List<IntegrityItem> current = new(IntegrityChunkCodec.MaximumItemsPerChunk);
        HashSet<string>? keys = new(StringComparer.Ordinal);
        int size = 2;
        long completedBytes = 0;
        foreach (IntegrityItem? item in entries)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key))
                throw new ArgumentException("Integrity keys must be present and unique within the scope.", nameof(entries));
            int measured = IntegrityDigest.MeasureEntry(item);
            if (measured > MaximumSingleEntryBytes) throw new ArgumentException("One integrity entry exceeds the chunk limit.", nameof(entries));
            int nextSize = size + measured + (current.Count == 0 ? 0 : 1);
            if (current.Count > 0 && (current.Count == IntegrityChunkCodec.MaximumItemsPerChunk || nextSize > TargetBytes))
            {
                if (chunks.Count >= IntegrityChunkCodec.MaximumChunks - 1) throw new ArgumentException("Too many integrity chunks.", nameof(entries));
                completedBytes += size;
                chunks.Add(current.ToArray());
                current.Clear();
                size = 2;
            }
            size += measured + (current.Count == 0 ? 0 : 1);
            if (completedBytes + size > IntegrityChunkCodec.MaximumSnapshotBytes) throw new ArgumentException("Integrity snapshot exceeds its size limit.", nameof(entries));
            current.Add(item);
        }
        if (current.Count > 0 || chunks.Count == 0) chunks.Add(current.ToArray());
        (int Bytes, byte[] Digest)[] measurements = chunks.Select(IntegrityDigest.MeasureChunk).ToArray();
        long totalBytes = measurements.Sum(x => (long)x.Bytes);
        if (totalBytes > IntegrityChunkCodec.MaximumSnapshotBytes) throw new ArgumentException("Integrity snapshot exceeds its size limit.", nameof(entries));
        byte[] digest = IntegrityDigest.Combine(measurements.Select(x => x.Digest).ToArray());
        List<QueuedBatch> batches = new(chunks.Count);
        for (int index = 0; index < chunks.Count; index++)
        {
            Guid id = Guid.CreateVersion7();
            IntegrityChunk chunk = new(IntegrityChunkCodec.SchemaVersion, id, enqueuedAt, scopeId, scopeRevision, snapshotId,
                generation, observedAt, outcome, coverageGap, partialReason, index, chunks.Count, entries.Count, totalBytes, digest, chunks[index]);
            batches.Add(new(id, enqueuedAt, Math.Max(1, chunks[index].Count), IntegrityChunkCodec.Serialize(chunk)));
        }
        return batches;
    }
}
