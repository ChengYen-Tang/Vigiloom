using System.Security.Cryptography;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Inventory;

/// <summary>Verifies a complete staged generation before it becomes the current source snapshot.</summary>
internal static class SnapshotVerification
{
    internal static bool IsComplete(IReadOnlyList<InventoryChunk> chunks)
    {
        if (chunks.Count is < 1 or > InventoryChunkCodec.MaximumChunks) return false;
        InventoryChunk[] ordered = chunks.OrderBy(chunk => chunk.ChunkIndex).ToArray();
        InventoryChunk? manifest = ordered[0];
        if (ordered.Length != manifest.ChunkCount) return false;
        HashSet<string>? keys = new(StringComparer.Ordinal);
        List<byte[]> digests = new(ordered.Length);
        long bytes = 0;
        int count = 0;
        int memberCount = 0;
        int? updateServerSelection = null;
        Guid? updateServiceId = null;
        bool updateSourceSeen = false;
        for (int index = 0; index < ordered.Length; index++)
        {
            InventoryChunk? chunk = ordered[index];
            if (chunk.ChunkIndex != index || chunk.SchemaVersion != manifest.SchemaVersion || chunk.SnapshotId != manifest.SnapshotId ||
                chunk.Generation != manifest.Generation || chunk.Source != manifest.Source || chunk.ObservedAt != manifest.ObservedAt ||
                chunk.Outcome != manifest.Outcome || chunk.PartialReason != manifest.PartialReason || chunk.ChunkCount != manifest.ChunkCount || chunk.TotalItems != manifest.TotalItems ||
                chunk.TotalBytes != manifest.TotalBytes || !CryptographicOperations.FixedTimeEquals(chunk.Digest, manifest.Digest)) return false;
            foreach (InventoryEntry? item in chunk.Items)
            {
                if (!keys.Add(item.Key)) return false;
                if (manifest.SchemaVersion == InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion)
                {
                    if (updateSourceSeen && (updateServerSelection != item.UpdateServerSelection || updateServiceId != item.UpdateServiceId)) return false;
                    updateServerSelection = item.UpdateServerSelection;
                    updateServiceId = item.UpdateServiceId;
                    updateSourceSeen = true;
                }
                memberCount += (item.Members?.Count ?? 0) + (item.UpdateCves?.Count ?? 0) + (item.UpdateKbs?.Count ?? 0) + (item.UpdateSupersededIds?.Count ?? 0);
                if (memberCount > InventoryChunkCodec.MaximumSnapshotMembers) return false;
            }
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(chunk.Items);
            bytes += measured.Bytes;
            count += chunk.Items.Count;
            if (bytes > manifest.TotalBytes || count > manifest.TotalItems) return false;
            digests.Add(measured.Digest);
        }
        return bytes == manifest.TotalBytes && count == manifest.TotalItems &&
            CryptographicOperations.FixedTimeEquals(InventoryDigest.Combine(digests), manifest.Digest);
    }
}
