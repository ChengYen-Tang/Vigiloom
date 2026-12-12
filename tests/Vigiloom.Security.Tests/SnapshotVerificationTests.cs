using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class SnapshotVerificationTests
{
    [TestMethod]
    public void Verify_RequiresOneUpdateSourceAcrossRelationshipChunks()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid snapshot = Guid.CreateVersion7();
        Guid firstId = Guid.CreateVersion7();
        Guid secondId = Guid.CreateVersion7();
        InventoryEntry first = new($"{firstId:D}:1", "first", UpdateId: firstId, UpdateRevision: 1, UpdateInstalled: true,
            UpdateRebootRequired: false, UpdateCves: [], UpdateKbs: [], UpdateServerSelection: 0, UpdateServiceId: Guid.Empty, UpdateSupersededIds: []);
        InventoryEntry second = first with { Key = $"{secondId:D}:1", Name = "second", UpdateId = secondId };
        Assert.IsTrue(SnapshotVerification.IsComplete(Build(first, second)));
        Assert.IsFalse(SnapshotVerification.IsComplete(Build(first, second with { UpdateServerSelection = 2 })));
        Assert.IsFalse(SnapshotVerification.IsComplete(Build(first, second with { UpdateServiceId = Guid.CreateVersion7() })));

        InventoryChunk[] Build(InventoryEntry a, InventoryEntry b)
        {
            InventoryEntry[][] entries = [[a], [b]];
            (int Bytes, byte[] Digest)[] measured = entries.Select(InventoryDigest.MeasureChunk).ToArray();
            byte[] digest = InventoryDigest.Combine(measured.Select(x => x.Digest).ToArray());
            return Enumerable.Range(0, 2).Select(i => new InventoryChunk(InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion,
                Guid.CreateVersion7(), now, snapshot, 1, InventorySource.WindowsUpdate, now, InventoryOutcome.Partial, i, 2, 2,
                measured.Sum(x => (long)x.Bytes), digest, entries[i])).ToArray();
        }
    }

    [TestMethod]
    public void Verify_RejectsUpdateReferencesOverLimitAcrossValidChunks()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid snapshot = Guid.CreateVersion7();
        string[] references = Enumerable.Repeat("CVE-2025-1234", 5_000).ToArray();
        InventoryEntry[][] entries = Enumerable.Range(0, 2).Select(part => Enumerable.Range(0, 11).Select(i =>
        {
            Guid id = Guid.CreateVersion7();
            return new InventoryEntry($"{id:D}:1", $"update-{part}-{i}", UpdateId: id, UpdateRevision: 1,
                UpdateInstalled: true, UpdateRebootRequired: false, UpdateCves: references, UpdateKbs: []);
        }).ToArray()).ToArray();
        (int Bytes, byte[] Digest)[] measured = entries.Select(InventoryDigest.MeasureChunk).ToArray();
        byte[] digest = InventoryDigest.Combine(measured.Select(x => x.Digest).ToArray());
        long total = measured.Sum(x => (long)x.Bytes);
        InventoryChunk[] chunks = Enumerable.Range(0, 2).Select(i => new InventoryChunk(InventoryChunkCodec.WindowsUpdateSchemaVersion,
            Guid.CreateVersion7(), now, snapshot, 1, InventorySource.WindowsUpdate, now, InventoryOutcome.Partial,
            i, 2, 22, total, digest, entries[i])).ToArray();
        foreach (InventoryChunk? chunk in chunks) Assert.IsTrue(InventoryChunkCodec.TryRead(InventoryChunkCodec.Serialize(chunk), out _));
        Assert.IsFalse(SnapshotVerification.IsComplete(chunks));
    }
    [TestMethod]
    public void Verify_AcceptsOutOfOrderAndRejectsMissingOrMutatedChunks()
    {
        InventoryChunk[] chunks = Create();
        Assert.IsTrue(SnapshotVerification.IsComplete([chunks[1], chunks[0]]));
        Assert.IsFalse(SnapshotVerification.IsComplete([chunks[0]]));
        Assert.IsFalse(SnapshotVerification.IsComplete([chunks[0], chunks[0]]));
        Assert.IsFalse(SnapshotVerification.IsComplete([chunks[0], chunks[1] with { Items = [chunks[1].Items[0] with { Version = "changed" }] }]));
        Assert.IsFalse(SnapshotVerification.IsComplete([chunks[0], chunks[1] with { ObservedAt = chunks[1].ObservedAt.AddSeconds(1) }]));
        Assert.IsFalse(SnapshotVerification.IsComplete([chunks[0], chunks[1] with { PartialReason = InventoryPartialReason.AccessDenied }]));
    }

    [TestMethod]
    public void Verify_RejectsDuplicateKeysAcrossChunksEvenWithMatchingDigest()
    {
        InventoryChunk[] chunks = Create(duplicate: true);
        Assert.IsFalse(SnapshotVerification.IsComplete(chunks));
    }

    private static InventoryChunk[] Create(bool duplicate = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid source = Guid.CreateVersion7();
        InventoryEntry[][] entries = [[new("a", "a", "1", "amd64")], [new(duplicate ? "a" : "b", "b", "2", "amd64")]];
        (int Bytes, byte[] Digest)[] measured = entries.Select(InventoryDigest.MeasureChunk).ToArray();
        byte[] digest = InventoryDigest.Combine(measured.Select(item => item.Digest).ToArray());
        long total = measured.Sum(item => (long)item.Bytes);
        return Enumerable.Range(0, 2).Select(index => new InventoryChunk(InventoryChunkCodec.SchemaVersion, Guid.CreateVersion7(), now,
            source, 1, InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, index, 2, 2, total, digest, entries[index])).ToArray();
    }
}
