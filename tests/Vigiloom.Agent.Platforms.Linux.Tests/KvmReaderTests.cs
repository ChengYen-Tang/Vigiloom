using Vigiloom.Agent.Platforms.Linux.Virtualization;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Platforms.Linux.Tests;

[TestClass]
public sealed class KvmReaderTests
{
    [TestMethod]
    public void UsesDomainIdAndDropsCountersAcrossMigrations()
    {
        KvmReader reader = new();
        DateTimeOffset at = DateTimeOffset.UtcNow;
        Guid id = Guid.CreateVersion7();
        string list = $"{id:D} build server\n";
        static string Stats(long cpu, long rx, int state = 1) => $"""
            Domain: 'build server'
              state.state={state}
              vcpu.current=2
              cpu.time={cpu}
              net.count=2
              net.0.rx.bytes={rx}
              net.1.rx.bytes=500
              balloon.current=2048
              block.count=2
              block.0.capacity=4000
              block.1.capacity=5000

            """;
        VirtualMachine first = reader.Parse(list, Stats(0, 0), at).Single();
        Assert.AreEqual(id, first.Id);
        Assert.AreEqual(VmPower.Running, first.Power);
        Assert.IsNull(first.CpuPercent);
        Assert.AreEqual(2097152L, first.MemoryBytes);
        Assert.AreEqual(9000L, first.DiskCapacityBytes);
        VirtualMachine next = reader.Parse(list, Stats(30_000_000_000, 600), at.AddMinutes(1)).Single();
        Assert.AreEqual(25d, next.CpuPercent);
        Assert.AreEqual(10d, next.ReceiveBytesPerSecond);
        Assert.IsNull(next.SendBytesPerSecond);
        Assert.IsEmpty(reader.Parse("", "", at.AddMinutes(2)));
        Assert.IsNull(reader.Parse(list, Stats(90_000_000_000, 1800), at.AddMinutes(3)).Single().ReceiveBytesPerSecond);
        Assert.IsNull(reader.Parse(list, Stats(0, 0), at.AddMinutes(4)).Single().CpuPercent);
        Assert.AreEqual(VmPower.Off, reader.Parse(list, Stats(0, 0, 5), at.AddMinutes(5)).Single().Power);
        Assert.Throws<InvalidDataException>(() => reader.Parse(list, "", at));
    }
}
