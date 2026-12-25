using System.Text;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Application.Vulnerabilities.Fedora;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class FedoraTests
{
    [TestMethod]
    [DataRow("1:1-1", "0:99-1", 1)]
    [DataRow("0:2~rc1-1", "0:2-1", -1)]
    [DataRow("0:2^git-1", "0:2-1", 1)]
    [DataRow("0:2^git-1", "0:2.1-1", -1)]
    [DataRow("0:2.10-1.fc42", "0:2.9-1.fc42", 1)]
    [DataRow("0:2+01-1", "0:2.1-1", 0)]
    [DataRow("0:2-10", "0:2-2", 1)]
    public void OrdersEvr(string left, string right, int expected) =>
        Assert.AreEqual(expected, Math.Sign(RpmVersion.Parse(left)!.Value.CompareTo(RpmVersion.Parse(right)!.Value)));

    internal const string Xml = """
        <updates><update type="security" status="stable"><id>FEDORA-2025-16acfe9927</id><release>Fedora 42</release>
        <severity>Low</severity><description>Resolve CVE-2025-7039</description>
        <pkglist><collection><package name="glib2" version="2.84.4" release="1.fc42" epoch="0" arch="x86_64"/></collection></pkglist>
        </update></updates>
        """;

    internal static FedoraCatalog Read(int release = 42)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(Xml));
        return FedoraReader.Read(stream, new(release, "x86_64"), true, 100, default);
    }

    [TestMethod]
    public void RejectsMissingAndOversizedAdvisories()
    {
        using MemoryStream empty = new(Encoding.UTF8.GetBytes("<updates/>"));
        Assert.ThrowsExactly<InvalidDataException>(() => FedoraReader.Read(empty, new(42, "x86_64"), true, 1, default));
        using MemoryStream feed = new(Encoding.UTF8.GetBytes(Xml));
        Assert.ThrowsExactly<InvalidDataException>(() => FedoraReader.Read(feed, new(42, "x86_64"), true, 0, default));
    }

    [TestMethod]
    public void RequiresExactDistributionAndPackageIdentity()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => Read(43));
        FedoraCatalog catalog = Read();
        Assert.AreEqual("CVE-2025-7039", catalog.Advisories.Single().References.Single());
        InventoryEntry item = new("glib2", "glib2", "0:2.84.4-1.fc42", "x86_64", "Fedora Project");
        LinuxPackageFinding Find(params InventoryEntry[] entries) => FedoraMatch.Evaluate(entries, catalog.Index(), default).Single();
        Assert.AreEqual(MatchState.Fixed, Find(item).State);
        Assert.AreEqual("FEDORA-2025-16acfe9927", Find(item).AdvisoryId);
        Assert.AreEqual(MatchState.Affected, Find(item with { Version = "0:2.84.3-1.fc42" }).State);
        Assert.AreEqual(MatchState.Unknown, Find(item with { Version = "bad" }).State);
        Assert.AreEqual(MatchState.Unknown, Find(item with { Supplier = "Other" }).State);
        Assert.AreEqual(MatchState.Unknown, Find(item with { Architecture = "aarch64" }).State);
        Assert.AreEqual(MatchState.Unknown, Find(item, item with { Version = "0:2.84.3-1.fc42" }).State);
    }
}
