using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Contracts.Tests;

[TestClass]
public sealed class IntegrityKeyTests
{
    [TestMethod]
    [DataRow(IntegrityItemKind.Directory, "d", true)]
    [DataRow(IntegrityItemKind.Directory, "f", false)]
    [DataRow(IntegrityItemKind.RegistryKey, "k", true)]
    [DataRow(IntegrityItemKind.File, "f", false)]
    [DataRow(IntegrityItemKind.File, "f/", false)]
    [DataRow(IntegrityItemKind.File, "f/+a/", false)]
    [DataRow(IntegrityItemKind.File, "f/+file//+b", false)]
    [DataRow(IntegrityItemKind.File, "f/+%E6%B8%AC/+a%20b", true)]
    [DataRow(IntegrityItemKind.File, "f/+%2f", false)]
    [DataRow(IntegrityItemKind.File, "f/+%61", false)]
    [DataRow(IntegrityItemKind.File, "f/+%00", false)]
    [DataRow(IntegrityItemKind.File, "f/+..", false)]
    [DataRow(IntegrityItemKind.RegistryValue, "v/+key/+", true)]
    [DataRow(IntegrityItemKind.RegistryValue, "v/+/+key", false)]
    public void ValidatesCanonicalComponents(IntegrityItemKind kind, string key, bool valid) =>
        Assert.AreEqual(valid, IntegrityKey.IsValid(kind, key));
}
