using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Hosting.Inventory;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class ProcessInventoryTests(TestContext context)
{
    [TestMethod]
    public async Task SnapshotIncludesSystemProcessesEvenWhenTheirDetailsAreUnavailable()
    {
        InventoryReadResult<InventoryEntry> snapshot = await new InventoryCollector(TimeProvider.System)
            .ReadAsync(InventorySource.HostProcesses, context.CancellationToken, collectCommandLine: true);
        InventoryEntry self = snapshot.Items.Single(item => item.NumericId == Environment.ProcessId);
        Assert.IsNotNull(self.ProcessStartedAt);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsNotNull(self.RunAs);
            Assert.IsNotNull(self.ExecutablePath);
            Assert.Contains(item => item.NumericId == 4 && item.ProcessStartedAt.HasValue, snapshot.Items);
            Assert.AreEqual(InventoryReadStatus.Partial, snapshot.Status);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.Contains(item => item.NumericId == 1, snapshot.Items);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.IsNotEmpty(InventoryChunkBuilder.Build(Guid.CreateVersion7(), 1, InventorySource.HostProcesses,
            now, now, (InventoryOutcome)snapshot.Status, snapshot.Items, snapshot.PartialReason));
    }
}
