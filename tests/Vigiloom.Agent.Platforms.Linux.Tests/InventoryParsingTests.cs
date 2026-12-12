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
