using Vigiloom.Security.Application.Integrity;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class IntegrityChangesTests
{
    [TestMethod]
    public void FirstObservationAndChangedScopeRevisionEstablishBaseline()
    {
        Guid scope = Guid.CreateVersion7();
        IntegritySnapshot old = new(scope, 1, true, [new("old", IntegrityItemKind.File, "a", null, null)]);
        IntegritySnapshot next = new(scope, 2, true, [new("new", IntegrityItemKind.File, "b", null, null)]);
        IntegrityComparison initial = IntegrityChanges.Compare(null, old, StringComparer.Ordinal);
        IntegrityComparison changedPolicy = IntegrityChanges.Compare(old, next, StringComparer.Ordinal);
        Assert.IsTrue(initial.NewBaseline);
        Assert.IsEmpty(initial.Changes);
        Assert.IsTrue(changedPolicy.NewBaseline);
        Assert.IsEmpty(changedPolicy.Changes);
        Assert.ThrowsExactly<ArgumentException>(() => IntegrityChanges.Compare(next, old, StringComparer.Ordinal));
        Assert.ThrowsExactly<ArgumentException>(() => IntegrityChanges.Compare(old, next with { Complete = false }, StringComparer.Ordinal));
        Assert.ThrowsExactly<ArgumentException>(() => IntegrityChanges.Compare(old with { Complete = false }, next, StringComparer.Ordinal));
    }

    [TestMethod]
    public void CompleteObservationsReportContentSecurityOwnerAndExistenceChanges()
    {
        Guid scope = Guid.CreateVersion7();
        IntegrityItem unchanged = new("same", IntegrityItemKind.File, "a", "acl", "owner");
        IntegritySnapshot old = new(scope, 1, true, [unchanged, unchanged with { Key = "modified" }, unchanged with { Key = "removed" }]);
        IntegritySnapshot next = new(scope, 1, true, [unchanged, unchanged with { Key = "modified", SecurityDigest = "changed" }, unchanged with { Key = "added" }]);
        IntegrityComparison result = IntegrityChanges.Compare(old, next, StringComparer.Ordinal);
        Assert.IsFalse(result.NewBaseline);
        Assert.HasCount(3, result.Changes);
        Assert.IsTrue(result.Changes.Any(x => x.Kind == IntegrityChangeKind.Modified && x.After?.Key == "modified"));
        Assert.IsTrue(result.Changes.Any(x => x.Kind == IntegrityChangeKind.Added && x.After?.Key == "added"));
        Assert.IsTrue(result.Changes.Any(x => x.Kind == IntegrityChangeKind.Removed && x.Before?.Key == "removed"));
        Assert.HasCount(1, IntegrityChanges.Compare(old with { Entries = [unchanged] }, old with { Entries = [unchanged with { ContentDigest = "different" }] }, StringComparer.Ordinal).Changes);
        Assert.HasCount(1, IntegrityChanges.Compare(old with { Entries = [unchanged] }, old with { Entries = [unchanged with { Owner = "different" }] }, StringComparer.Ordinal).Changes);
        IntegrityComparison empty = IntegrityChanges.Compare(old, old with { Entries = [] }, StringComparer.Ordinal);
        Assert.HasCount(3, empty.Changes);
        Assert.IsTrue(empty.Changes.All(x => x.Kind == IntegrityChangeKind.Removed));
    }

    [TestMethod]
    public void ScopeAndKeySemanticsAreExplicit()
    {
        Guid scope = Guid.CreateVersion7();
        IntegrityItem entry = new("File", IntegrityItemKind.File, "a", null, null);
        IntegritySnapshot old = new(scope, 1, true, [entry]);
        IntegritySnapshot next = new(scope, 1, true, [entry with { Key = "file" }]);
        Assert.IsEmpty(IntegrityChanges.Compare(old, next, StringComparer.OrdinalIgnoreCase).Changes);
        Assert.HasCount(2, IntegrityChanges.Compare(old, next, StringComparer.Ordinal).Changes);
        Assert.ThrowsExactly<ArgumentException>(() => IntegrityChanges.Compare(old, next with { ScopeId = Guid.CreateVersion7() }, StringComparer.Ordinal));
        Assert.ThrowsExactly<ArgumentException>(() => IntegrityChanges.Compare(old, next with { Entries = [entry, entry] }, StringComparer.Ordinal));
    }

    [TestMethod]
    public void RegistryKeys_CompareUnicodeCaseWithoutCollapsingComponentBoundaries()
    {
        StringComparer comparer = IntegrityChanges.RegistryKeys;
        string upper = IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["ÄPFEL", "Name"]);
        string lower = IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["äpfel", "name"]);
        Assert.IsTrue(comparer.Equals(upper, lower));
        Assert.AreEqual(comparer.GetHashCode(upper), comparer.GetHashCode(lower));
        string slashInValue = IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["a/b"]);
        string nestedKey = IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["a", "b"]);
        Assert.IsFalse(comparer.Equals(slashInValue, nestedKey));
        Guid scope = Guid.CreateVersion7();
        IntegritySnapshot before = new(scope, 1, true, [new(upper, IntegrityItemKind.RegistryValue, "hash", null, null)]);
        IntegritySnapshot after = new(scope, 1, true, [new(lower, IntegrityItemKind.RegistryValue, "hash", null, null)]);
        Assert.IsEmpty(IntegrityChanges.Compare(before, after, comparer).Changes);
    }
}
