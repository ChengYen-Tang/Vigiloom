using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class InventoryChangesTests
{
    [TestMethod]
    public void SourcePackageEvidenceChange_IsRecorded()
    {
        InventoryEntry previous = new("libfoo:amd64", "libfoo", "1.0-1+b1", "amd64", SourcePackageName: "foo", SourcePackageVersion: "1.0-1");
        InventoryEntry current = previous with { SourcePackageVersion = "1.0-2" };
        IReadOnlyList<InventoryChange>? change = InventoryChanges.Compare([previous], [current]);
        Assert.HasCount(1, change);
        Assert.AreEqual(InventoryChangeKind.Modified, change[0].Kind);
        Assert.AreEqual("1.0-1", change[0].Before!.SourcePackageVersion);
        Assert.AreEqual("1.0-2", change[0].After!.SourcePackageVersion);
    }
    [TestMethod]
    public void Compare_ProcessKeepsStableIdentityDespiteEstimatedUtcDrift()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InventoryEntry process = new("linux:boot:42:100", "worker", NumericId: 42, ProcessStartedAt: now);
        Assert.IsEmpty(InventoryChanges.Compare([process], [process with { ProcessStartedAt = now.AddMilliseconds(5) }]));
        InventoryEntry reused = process with { Key = "linux:boot:42:200", ProcessStartedAt = now.AddSeconds(1) };
        IReadOnlyList<InventoryChange> changes = InventoryChanges.Compare([process], [reused]);
        Assert.HasCount(2, changes);
        Assert.IsTrue(changes.Any(x => x.Kind == InventoryChangeKind.Added));
        Assert.IsTrue(changes.Any(x => x.Kind == InventoryChangeKind.Removed));
    }
    [TestMethod]
    public void Compare_ReportsAdditionsRemovalsAndChangesWithCaseSensitiveKeys()
    {
        InventoryEntry[] previous = [new("A", "old"), new("unchanged", "same"), new("removed", "gone")];
        InventoryEntry[] current = [new("a", "new"), new("A", "updated"), new("unchanged", "same")];

        IReadOnlyList<InventoryChange> changes = InventoryChanges.Compare(previous, current);

        Assert.HasCount(3, changes);
        Assert.IsTrue(changes.Any(x => x.Kind == InventoryChangeKind.Added && x.After?.Key == "a"));
        Assert.IsTrue(changes.Any(x => x.Kind == InventoryChangeKind.Modified && x.Before?.Name == "old" && x.After?.Name == "updated"));
        Assert.IsTrue(changes.Any(x => x.Kind == InventoryChangeKind.Removed && x.Before?.Key == "removed"));
    }

    [TestMethod]
    public void Compare_TreatsGroupMembersAsSetButDistinguishesMissingFromEmpty()
    {
        InventoryEntry previous = new("group", "group", Members: ["b", "a"]);
        Assert.IsEmpty(InventoryChanges.Compare([previous], [previous with { Members = ["a", "b"] }]));
        Assert.IsEmpty(InventoryChanges.Compare([previous], [previous with { Members = ["a", "b", "a"] }]));
        Assert.HasCount(1, InventoryChanges.Compare([previous], [previous with { Members = ["A", "b"] }]));
        Assert.HasCount(1, InventoryChanges.Compare([previous with { Members = null }], [previous with { Members = [] }]));
        Assert.HasCount(1, InventoryChanges.Compare([previous], [previous with { Members = ["a"] }]));
    }

    [TestMethod]
    public void Compare_RejectsDuplicateKeysInsteadOfSilentlyLosingData()
    {
        InventoryEntry[] duplicate = [new("a", "first"), new("a", "second")];
        Assert.ThrowsExactly<ArgumentException>(() => InventoryChanges.Compare(duplicate, []));
        Assert.ThrowsExactly<ArgumentException>(() => InventoryChanges.Compare([], duplicate));
    }

    [TestMethod]
    public void Compare_CompleteEmptySnapshotRemovesPreviousItems()
    {
        IReadOnlyList<InventoryChange> changes = InventoryChanges.Compare([new("a", "a")], []);
        Assert.HasCount(1, changes);
        Assert.AreEqual(InventoryChangeKind.Removed, changes[0].Kind);
    }

    [TestMethod]
    public void Compare_ReportsChangesToEveryPublishedField()
    {
        InventoryEntry original = new("key", "name");
        InventoryEntry[] revisions =
        [
            original with { Name = "other" }, original with { Version = "1" },
            original with { Architecture = "x64" }, original with { Supplier = "vendor" },
            original with { NumericId = 1 }, original with { PrimaryGroupId = 1 },
            original with { Members = [] }, original with { InstalledOn = "today" },
            original with { OperatingSystem = "os" }, original with { ProcessArchitecture = "x86" },
            original with { Runtime = ".NET" }, original with { AvailableProcessorCount = 2 },
            original with { OperatingSystemFamily = "Linux" }, original with { DistributionId = "fedora" },
            original with { DistributionVersion = "42" }, original with { BootedAt = DateTimeOffset.UtcNow },
            original with { AgentVersion = "1.0" }, original with { TotalMemoryBytes = 1024 },
            original with { ResourceType = "interface" }, original with { ParentKey = "parent" },
            original with { Address = "127.0.0.1" }, original with { CapacityBytes = 4096 },
            original with { HardwareType = "Ethernet" }
        ];
        foreach (InventoryEntry? revision in revisions)
        {
            IReadOnlyList<InventoryChange> changes = InventoryChanges.Compare([original], [revision]);
            Assert.HasCount(1, changes);
            Assert.AreEqual(InventoryChangeKind.Modified, changes[0].Kind);
        }
    }
}
