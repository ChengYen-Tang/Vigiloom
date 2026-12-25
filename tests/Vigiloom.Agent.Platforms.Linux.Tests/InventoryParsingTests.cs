using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Agent.Platforms.Linux.Inventory;
using Vigiloom.Agent.Platforms.Linux.Processes;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Tests;

[TestClass]
public sealed class InventoryParsingTests(TestContext context)
{
    [TestMethod]
    public void SystemdRowsPreserveDescriptionAndFallbackStartupMode()
    {
        InventoryReadResult<ServiceObservation> result = ServiceReader.Parse(
            (InventoryReadStatus.Complete, "  a.service\tenabled  disabled\nb.service    static\n"),
            (InventoryReadStatus.Complete, "Id=a.service\nActiveState=active\nDescription=測試=a\n\nId=c.service\nActiveState=failed\nUnitFileState=masked\n"),
            context.CancellationToken);
        Assert.AreEqual(InventoryReadStatus.Complete, result.Status);
        Assert.AreSequenceEqual(new ServiceObservation[]
        {
            new("a.service", "測試=a", "active", "enabled"),
            new("b.service", "b.service", "not-loaded", "static"),
            new("c.service", "c.service", "failed", "masked")
        }, result.Items.OrderBy(item => item.Key, StringComparer.Ordinal));
    }

    [TestMethod]
    public void InvalidSystemdRowsKeepValidUnitsAndMarkSnapshotPartial()
    {
        InventoryReadResult<ServiceObservation> result = ServiceReader.Parse(
            (InventoryReadStatus.Complete, "broken\nvalid.service enabled\n"),
            (InventoryReadStatus.Complete, "Id=invalid.service\ninvalid\n"), context.CancellationToken);
        Assert.AreEqual(InventoryReadStatus.Partial, result.Status);
        Assert.AreEqual("valid.service", result.Items.Single().Key);
    }

    [TestMethod]
    public void DpkgDistinguishesInstalledPackagesFromUninstalledAndMalformedRows()
    {
        (PackageCommand.LineStatus status, InstalledSoftware? package) =
            DpkgReader.Parse("ii \tcurl\t8.5.0\tamd64\t\tcurl\t8.5.0");

        Assert.AreEqual(PackageCommand.LineStatus.Installed, status);
        Assert.IsNotNull(package);
        Assert.AreEqual("curl", package.SourceKey);
        Assert.AreEqual("8.5.0", package.SourcePackageVersion);
        Assert.IsNull(package.Supplier);
        Assert.AreEqual(PackageCommand.LineStatus.NotInstalled, DpkgReader.Parse("rc \tcurl\t8.5.0\tamd64\t\t\t").Status);
        Assert.AreEqual(PackageCommand.LineStatus.Invalid, DpkgReader.Parse("ii \tcurl\t8.5.0\tamd64\t\tcurl\t8.5.0\t").Status);
    }

    [TestMethod]
    public void RpmKeepsVersionedKeyAndRejectsControlCharacters()
    {
        (PackageCommand.LineStatus status, InstalledSoftware? package) = RpmReader.Parse("curl\t0:8.5.0-1\tx86_64\t(none)");

        Assert.AreEqual(PackageCommand.LineStatus.Installed, status);
        Assert.IsNotNull(package);
        Assert.AreEqual("curl:x86_64:0:8.5.0-1", package.SourceKey);
        Assert.IsNull(package.Supplier);
        Assert.AreEqual(PackageCommand.LineStatus.Invalid, RpmReader.Parse("curl\t0:8.5.0-1\tx86_64\tfoo\u001f").Status);
    }

    [TestMethod]
    [DataRow("fedora", "FEDORA-2026-abc security Important my-lib-1:2.0-3.fc42.x86_64 2026-03-01 01:02:03", "1:2.0-3.fc42")]
    [DataRow("rhel", "RHSA-2026:1234 Important/Sec. my-lib-2.0-1.el9.x86_64", "2.0-1.el9")]
    [DataRow("rocky", "RLSA-2026:1234 Important/Sec. my-lib-2.0-2.el9.x86_64", "2.0-2.el9")]
    [DataRow("almalinux", "ALSA-2026:1234 Important/Sec. my-lib-2.0-3.el9.x86_64", "2.0-3.el9")]
    public void DnfSecurityUpdatePreservesArchitectureAndVendorVersion(string distribution, string line, string fixedVersion)
    {
        (PackageCommand.LineStatus status, DnfReader.Row? row) = DnfReader.Parse(line);
        Assert.AreEqual(PackageCommand.LineStatus.Installed, status);
        Assert.IsNotNull(row);
        string? prefix = RpmSecurityUpdate.Prefix(distribution);
        Assert.IsNotNull(prefix);
        Assert.StartsWith(prefix, row.Update.Advisory);
        InventoryReadResult<InventoryEntry> rpm = new(InventoryReadStatus.Complete,
            [new("one", "my-lib", "0:1.0-1", "i686"), new("two", "my-lib", "0:1.0-1", "x86_64")]);
        InventoryReadResult<InventoryEntry> result = DnfReader.Attach(rpm, [row, row], $"{distribution}:9");
        Assert.IsEmpty(result.Items[0].RpmUpdates!);
        Assert.AreEqual(new RpmSecurityUpdate(line.Split(' ')[0], "Important", fixedVersion), result.Items[1].RpmUpdates!.Single());
        DnfReader.Row external = row with { Update = row.Update with { Advisory = "FEDORA-EPEL-2026-1234" } };
        Assert.HasCount(2, DnfReader.Attach(rpm, [row, external], $"{distribution}:9").Items[1].RpmUpdates!);
        Assert.AreSame(rpm, DnfReader.Attach(rpm, [row with { Architecture = "aarch64" }], prefix));
    }

    [TestMethod]
    public void DnfRejectsMalformedRowsWithoutTreatingThemAsEmpty()
    {
        Assert.AreEqual(PackageCommand.LineStatus.Invalid, DnfReader.Parse("RHSA-2026:1234 Important/Sec. broken").Status);
        Assert.AreEqual(PackageCommand.LineStatus.Invalid, DnfReader.Parse("repo unavailable").Status);
        Assert.AreEqual(PackageCommand.LineStatus.NotInstalled, DnfReader.Parse("Name Type Severity Package Issued").Status);
    }

    [TestMethod]
    public void ListenerParsingKeepsIpv6AddressAndAllOwnersAndMarksMalformedOutput()
    {
        const string output = "tcp\tLISTEN 0 128 [::1]:443 [::]:* users:((\"service with spaces\",pid=42,fd=7),(\"worker\",pid=43,fd=8))\n\n" +
            "udp UNCONN 0 0 127.0.0.1:53\n";

        InventoryReadResult<ListenerObservation> result = ListenerReader.Parse(output, InventoryReadStatus.Complete, context.CancellationToken);

        Assert.AreEqual(InventoryReadStatus.Partial, result.Status);
        Assert.AreEqual(InventoryPartialReason.Other, result.PartialReason);
        Assert.AreSequenceEqual(
            new ListenerObservation[] { new("tcp", "::1", 443, 42), new("tcp", "::1", 443, 43) }, result.Items.ToArray(), SequenceOrder.InAnyOrder);
    }
}
