using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Metrics;
using Vigiloom.Agent.Platforms.Windows.Metrics;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class ProcessSamplerTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void SnapshotIncludesOtherProcessesAndTracksCurrentProcessAcrossSamples()
    {
        TimeProvider clock = TimeProvider.System;
        ProcessRateTracker tracker = new(clock);
        ProcessSample Sample() => WindowsProcessSampler.Sample(clock, tracker, TimeSpan.FromMinutes(1),
            TestContext.CancellationToken, TimeSpan.FromSeconds(15));

        ProcessSample first = Sample();
        Assert.IsGreaterThan(1, first.Processes.Count);
        ProcessRate current = Sample().Processes.Single(item => item.Counters.Id == Environment.ProcessId);
        Assert.IsGreaterThan(0L, current.Counters.WorkingSetBytes);
        Assert.IsNotNull(current.CpuPercent);
    }

    public TestContext TestContext { get; set; } = null!;
}
