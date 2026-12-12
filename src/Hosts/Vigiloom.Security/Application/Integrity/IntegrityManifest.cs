using System.Security.Cryptography;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Security.Domain.Integrity;

namespace Vigiloom.Security.Application.Integrity;

internal static class IntegrityManifest
{
    internal static bool Matches(IntegrityScan scan, IntegrityOwner owner, IntegrityChunk chunk) =>
        scan.AgentId == owner.AgentId && scan.DeviceId == owner.DeviceId && scan.DeviceGeneration == owner.DeviceGeneration &&
        scan.ScopeId == chunk.ScopeId && scan.ScopeRevision == chunk.ScopeRevision && scan.Generation == chunk.Generation &&
        scan.SnapshotId == chunk.SnapshotId && scan.EnqueuedAt == chunk.EnqueuedAt && scan.ObservedAt == chunk.ObservedAt &&
        scan.Outcome == chunk.Outcome && scan.CoverageGap == chunk.CoverageGap && scan.PartialReason == chunk.PartialReason &&
        scan.ChunkCount == chunk.ChunkCount && scan.TotalItems == chunk.TotalItems && scan.TotalBytes == chunk.TotalBytes &&
        CryptographicOperations.FixedTimeEquals(scan.Digest, chunk.Digest);

    internal static bool Verify(IntegrityScan scan, IReadOnlyList<IntegrityChunk> chunks, IntegrityOwner owner, StringComparer? keyComparer = null)
    {
        if (chunks.Count != scan.ChunkCount) return false;
        HashSet<string>? keys = new(keyComparer ?? StringComparer.Ordinal);
        List<byte[]> digests = new(chunks.Count);
        long bytes = 0;
        int count = 0;
        for (int index = 0; index < chunks.Count; index++)
        {
            IntegrityChunk? chunk = chunks[index];
            if (chunk.ChunkIndex != index || !Matches(scan, owner, chunk)) return false;
            foreach (IntegrityItem? item in chunk.Items)
                if (!keys.Add(item.Key)) return false;
            (int Bytes, byte[] Digest) measured = IntegrityDigest.MeasureChunk(chunk.Items);
            bytes += measured.Bytes;
            count += chunk.Items.Count;
            if (bytes > scan.TotalBytes || count > scan.TotalItems) return false;
            digests.Add(measured.Digest);
        }
        return bytes == scan.TotalBytes && count == scan.TotalItems &&
            CryptographicOperations.FixedTimeEquals(IntegrityDigest.Combine(digests), scan.Digest);
    }
}
