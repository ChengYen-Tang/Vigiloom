using System.Text;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class MsrcWindowsProductTests
{
    private static InventoryEntry Host(string? installation = "Server Core") => new("host", "machine", "10.0.20348", "X64",
        OperatingSystem: "Windows", ProcessArchitecture: "X64", Runtime: ".NET", AvailableProcessorCount: 2,
        OperatingSystemFamily: "Windows", WindowsEdition: "ServerStandard", WindowsRelease: "21H2", WindowsBuild: 20348,
        WindowsRevision: 3000, WindowsInstallationType: installation);

    [TestMethod]
    public void OnlyReferencedIdsCanDisambiguateRepeatedProductLabels()
    {
        MsrcDocument doc = MsrcCvrfReader.Read(Encoding.UTF8.GetBytes(MsrcCvrfReaderTests.Example), 10000, 100);
        const string target = "Windows Server 2022";
        doc = doc with { Products = new Dictionary<string, string>(doc.Products) { ["another"] = target } };
        MsrcCandidate item = new(doc.Id, doc, doc.Advisories.Single());
        Assert.IsTrue(MsrcWindowsProduct.Match(item, target).Referenced);
        MsrcAdvisory mixed = item.Advisory with { ProductStatuses = [.. item.Advisory.ProductStatuses, new("another", 3)] };
        Assert.IsNull(MsrcWindowsProduct.Match(item with { Advisory = mixed }, target).Referenced);
    }

    [TestMethod]
    public void ProductName_RecognizesWindows11Enterprise26H2OnlyWithMatchingClientEvidence()
    {
        InventoryEntry client = Host("Client") with { WindowsBuild = 26300, WindowsRelease = "26H2", WindowsEdition = "Enterprise" };
        Assert.AreEqual("Windows 11 Version 26H2 for x64-based Systems", MsrcWindowsProduct.ProductName(client));
        Assert.IsNull(MsrcWindowsProduct.ProductName(client with { WindowsInstallationType = "Server" }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(client with { WindowsBuild = 26100 }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(client with { WindowsRelease = "25H2" }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(client with { Architecture = "Arm64" }));
    }

    [TestMethod]
    public void ProductName_RequiresExactSupportedReleaseAndInstallationType()
    {
        Assert.AreEqual("Windows Server 2022 (Server Core installation)", MsrcWindowsProduct.ProductName(Host()));
        Assert.AreEqual("Windows Server 2022", MsrcWindowsProduct.ProductName(Host("Server")));
        Assert.IsNull(MsrcWindowsProduct.ProductName(Host(null)));
        Assert.IsNull(MsrcWindowsProduct.ProductName(Host() with { Architecture = "Arm64" }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(Host() with { WindowsEdition = "ServerAzure" }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(Host() with { WindowsBuild = 26100 }));
        Assert.IsNull(MsrcWindowsProduct.ProductName(Host() with { WindowsRelease = null }));
    }

    [TestMethod]
    [DataRow(14393, "1607", "Windows Server 2016")]
    [DataRow(17763, "1809", "Windows Server 2019")]
    [DataRow(20348, "21H2", "Windows Server 2022")]
    [DataRow(26100, "24H2", "Windows Server 2025")]
    public void ProductName_MapsSupportedWindowsServerReleases(int build, string release, string expected)
    {
        InventoryEntry host = Host("Server") with { WindowsBuild = build, WindowsRelease = release };
        Assert.AreEqual(expected, MsrcWindowsProduct.ProductName(host));
        Assert.AreEqual(expected + " (Server Core installation)", MsrcWindowsProduct.ProductName(host with { WindowsInstallationType = "Server Core" }));
    }

    [TestMethod]
    public void HasProductReference_UsesScopedVendorRecordsAndPreservesAmbiguity()
    {
        MsrcDocument doc = MsrcCvrfReader.Read(Encoding.UTF8.GetBytes(MsrcCvrfReaderTests.Example), 10000, 100);
        MsrcCandidate candidate = new(doc.Id, doc, doc.Advisories.Single());
        Assert.AreSequenceEqual(new[] { "Moderate" }, MsrcWindowsProduct.Match(candidate, "Windows Server 2022 (Server Core installation)").Severities());
        Assert.IsTrue(MsrcWindowsProduct.Match(candidate, "Windows Server 2022 (Server Core installation)").Referenced);
        Assert.IsTrue(MsrcWindowsProduct.Match(candidate, "Windows Server 2022").VendorKnownAffected);
        Assert.IsFalse(MsrcWindowsProduct.Match(candidate, "Windows Server 2022 (Server Core installation)").VendorKnownAffected);
        MsrcCandidate mixed = candidate with { Advisory = candidate.Advisory with { ProductStatuses = [.. candidate.Advisory.ProductStatuses, new("11923", 2)] } };
        Assert.IsTrue(MsrcWindowsProduct.Match(mixed, "Windows Server 2022").VendorKnownAffected);
        Assert.IsTrue(MsrcWindowsProduct.Match(mixed, "Windows Server 2022").HasOtherProductStatus);
        Assert.IsFalse(MsrcWindowsProduct.Match(candidate, "Windows Server 2019").Referenced);
        Assert.IsNull(MsrcWindowsProduct.Match(candidate with { Advisory = candidate.Advisory with { HasUnscopedStatus = true } }, "Windows Server 2022").Referenced);
        MsrcDocument ambiguous = doc with { AmbiguousProductIds = new HashSet<string> { "11923" } };
        Assert.IsEmpty(MsrcWindowsProduct.Match(candidate with { Document = ambiguous }, "Windows Server 2022").Severities());
        Assert.IsFalse(MsrcWindowsProduct.Match(candidate with { Document = ambiguous }, "Windows Server 2022").VendorKnownAffected);
        Assert.IsNull(MsrcWindowsProduct.Match(candidate with { Document = ambiguous }, "Windows Server 2022").Referenced);
        Assert.IsNull(MsrcWindowsProduct.Match(candidate with { Document = ambiguous }, "Windows Server 2019").Referenced);
    }

    [TestMethod]
    public void Match_UnresolvedRemediationInvalidatesEarlierPositiveStatus()
    {
        MsrcDocument doc = MsrcCvrfReader.Read(Encoding.UTF8.GetBytes(MsrcCvrfReaderTests.Example), 10000, 100);
        MsrcAdvisory advisory = doc.Advisories.Single() with
        {
            ProductStatuses = [new("11923", 3), new("11923", 2)],
            Remediations = [new("missing", null, null, null, null)]
        };
        MsrcProductMatch match = MsrcWindowsProduct.Match(new(doc.Id, doc, advisory), "Windows Server 2022");
        Assert.IsNull(match.Referenced);
        Assert.IsFalse(match.VendorKnownAffected);
        Assert.IsFalse(match.HasOtherProductStatus);
        Assert.IsEmpty(match.Severities());
    }

    [TestMethod]
    public void ProductDiscovery_FindsCvesWithoutAgentCveInputAndMarksGaps()
    {
        MsrcDocument doc = MsrcCvrfReader.Read(Encoding.UTF8.GetBytes(MsrcCvrfReaderTests.Example), 10000, 100);
        MsrcAdvisory advisory = doc.Advisories.Single();
        MsrcProductDiscoveryResult result = MsrcProductDiscovery.Discover(doc);
        Assert.IsTrue(result.Complete);
        Assert.Contains(new MsrcProductCandidate("Windows Server 2022 (Server Core installation)", advisory.Cve), result.Candidates);

        MsrcDocument unscoped = doc with { Advisories = [advisory with { HasUnscopedStatus = true }] };
        Assert.IsFalse(MsrcProductDiscovery.Discover(unscoped).Complete);
        MsrcDocument duplicate = doc with { DuplicateAdvisoryIds = new HashSet<string> { advisory.Cve } };
        Assert.IsFalse(MsrcProductDiscovery.Discover(duplicate).Complete);
        MsrcDocument noScope = doc with { Advisories = [advisory with { ProductStatuses = [], Remediations = [] }] };
        Assert.IsFalse(MsrcProductDiscovery.Discover(noScope).Complete);
        MsrcDocument ambiguous = doc with { AmbiguousProductIds = new HashSet<string> { "11923" } };
        Assert.IsFalse(MsrcProductDiscovery.Discover(ambiguous).Complete);
        Assert.IsFalse(MsrcProductDiscovery.Discover(doc with { HasVulnerabilitySection = false }).Complete);
    }
}
