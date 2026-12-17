using System.ComponentModel;
using Vigiloom.Agent.Core.Metrics;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class ProcessSamplerTests
{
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
