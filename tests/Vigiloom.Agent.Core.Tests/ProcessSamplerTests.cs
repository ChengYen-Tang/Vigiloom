using System.ComponentModel;
using Vigiloom.Agent.Core.Metrics;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class ProcessSamplerTests
{
    [TestMethod]
    public void LinuxReadsOnlyStorageCountersAndRequiresValidConsecutiveSamples()
    {
        Assert.AreEqual(new ProcessIoSnapshot(12, 34),
            LinuxProcessDisk.Parse("rchar: 1000\nwchar: 8000\nread_bytes: 12\nwrite_bytes: 34\ncancelled_write_bytes: 9\n"u8));
        Assert.IsNull(LinuxProcessDisk.Parse("rchar: 1\nwchar: 2\n"u8));
        Assert.IsNull(LinuxProcessDisk.Parse("read_bytes: 123a\nwrite_bytes: 1\n"u8));
        ProcessRateTracker tracker = new(TimeProvider.System);
        ProcessCounters sample = new(5, 100, TimeSpan.Zero, 15, new(50, 100));
        ProcessRate Next(long seconds, ProcessCounters current) => Assert.ContainsSingle(tracker.Update([current],
            TimeProvider.System.TimestampFrequency * seconds, TimeSpan.FromSeconds(3)));
        Assert.IsNull(Next(0, sample).DiskReadBytesPerSecond);
        ProcessRate valid = Next(2, sample with { Disk = new(90, 100) });
        Assert.AreEqual(20d, valid.DiskReadBytesPerSecond);
        Assert.AreEqual(0d, valid.DiskWriteBytesPerSecond);
        Assert.IsNull(Next(3, sample).DiskReadBytesPerSecond);
        Assert.IsNull(Next(4, sample with { Disk = null }).DiskWriteBytesPerSecond);
        Assert.IsNull(Next(5, sample).DiskReadBytesPerSecond);
        Assert.IsNull(Next(9, sample).DiskReadBytesPerSecond);
        Assert.IsNull(Next(10, sample with { StartedUtcTicks = 101 }).DiskWriteBytesPerSecond);
    }

    [TestMethod]
    public void ProtectedOrExitedProcessesAreSkippedButUnexpectedErrorsAreNot()
    {
        Assert.IsTrue(ProcessSampler.IsSkippedProcess(new UnauthorizedAccessException()));
        Assert.IsTrue(ProcessSampler.IsSkippedProcess(new Win32Exception(OperatingSystem.IsWindows() ? 5 : 13)));
        Assert.IsFalse(ProcessSampler.IsSkippedProcess(new Win32Exception(12345)));
        Assert.IsFalse(ProcessSampler.IsSkippedProcess(new NotSupportedException()));
    }

    [TestMethod]
    public void RatesIncludeProcessesBeyondTheFormerLimitAndExcludeReusedPids()
    {
        ProcessRateTracker tracker = new(TimeProvider.System);
        ProcessCounters[] samples = Enumerable.Range(1, 300).Select(id => new ProcessCounters(id, 1, TimeSpan.Zero, 1)).ToArray();
        tracker.Update(samples, 0, TimeSpan.FromMinutes(1));
        samples[0] = samples[0] with { StartedUtcTicks = 2 };
        IReadOnlyList<ProcessRate> rates = tracker.Update(samples, TimeProvider.System.TimestampFrequency, TimeSpan.FromMinutes(1));
        Assert.HasCount(300, rates);
        Assert.IsNull(rates[0].CpuPercent);
        Assert.AreEqual(0d, rates[^1].CpuPercent);
    }
}
