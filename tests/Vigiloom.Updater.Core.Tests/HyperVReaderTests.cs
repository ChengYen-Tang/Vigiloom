using Vigiloom.Contracts.Agent;
using Vigiloom.Updater.Core.Virtualization;

namespace Vigiloom.Updater.Core.Tests;

[TestClass]
public sealed class HyperVReaderTests
{
    [TestMethod]
    public void ReportsGuestStateAndLeavesUnavailableCountersUnknown()
    {
        Guid id = Guid.CreateVersion7();
        VirtualMachine guest = HyperVReader.Describe(id, "worker", 2, "Windows", 12500, 4, 42, 1024);
        Assert.AreEqual(id, guest.Id);
        Guid adapter = Guid.CreateVersion7();
        Assert.AreEqual(id, HyperVReader.CounterOwner($"worker adapter {{{id}}} {{{adapter}}}", [id]));
        Assert.IsNull(HyperVReader.CounterOwner($"worker adapter {{{id}}} {{{adapter}}}", [id, adapter]));
        Assert.AreEqual(12L, guest.UptimeSeconds);
        Assert.AreEqual(1073741824L, guest.MemoryBytes);
        Assert.AreEqual(42d, guest.CpuPercent);
        Assert.AreEqual(VmPower.Running, guest.Power);
        VirtualMachine stopped = HyperVReader.Describe(id, "worker", 3, "", 0, 4, 0, 0);
        Assert.AreEqual(VmPower.Off, stopped.Power);
        Assert.IsNull(stopped.OperatingSystem);
        Assert.IsNull(stopped.CpuPercent);
        Assert.IsNull(stopped.UptimeSeconds);
        Assert.IsNull(stopped.MemoryBytes);
    }
}
