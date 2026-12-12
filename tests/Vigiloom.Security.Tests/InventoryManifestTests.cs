using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Inventory;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class InventoryManifestTests
{
    [TestMethod]
    public void Matches_RejectsChangedOwnerAndManifestWithoutDependingOnBatchIdentity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 3);
        (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([]);
        InventoryChunk chunk = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 2,
            InventorySource.LinuxGroups, now, InventoryOutcome.Complete, 0, 1, 0,
            measured.Bytes, InventoryDigest.Combine([measured.Digest]), []);
        InventorySnapshot snapshot = new(owner, chunk, now);

        Assert.IsTrue(InventoryManifest.Matches(snapshot, owner, chunk with { BatchId = Guid.CreateVersion7() }));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner with { DeviceGeneration = 4 }, chunk));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner with { DeviceId = Guid.CreateVersion7() }, chunk));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner, chunk with { SnapshotId = Guid.CreateVersion7() }));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner, chunk with { Outcome = InventoryOutcome.Partial }));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner, chunk with { PartialReason = InventoryPartialReason.AccessDenied }));
        Assert.IsFalse(InventoryManifest.Matches(snapshot, owner, chunk with { Digest = new byte[32] }));
    }
}
