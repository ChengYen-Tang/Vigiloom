using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.BuildingBlocks.Windows.Metrics;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Tests.Metrics;

[TestClass]
public sealed class WindowsCounterTests
{
    [TestMethod]
    public void BaselineIsNotAZeroReadingOrAnError()
    {
        PerformanceSample baseline = new(new(new Dictionary<string, double>(), null, false), new([], false));
        List<AgentMetricPoint> points = [];
        List<string> unavailable = [];
        Dictionary<string, string> failures = [];
        HostMetricCollector.AddWindowsCounters(baseline, DateTimeOffset.UtcNow, points, unavailable, failures);
        Assert.IsEmpty(points);
        Assert.IsEmpty(unavailable);
        Assert.IsEmpty(failures);
    }

    [TestMethod]
    public void DiskFailureKeepsPerCoreAndTotalPercentages()
    {
        PerformanceSample sample = new(new(new Dictionary<string, double> { ["0,1"] = 30 }, 25, false), null);
        List<AgentMetricPoint> points = [];
        List<string> unavailable = [];
        Dictionary<string, string> failures = [];
        HostMetricCollector.AddWindowsCounters(sample, DateTimeOffset.UtcNow, points, unavailable, failures);
        Assert.AreEqual("disk_io", unavailable.Single());
        Assert.AreEqual(AgentMetricUnavailableSource.Error, failures["disk_io"]);
        Assert.AreEqual(25d, points.Single(p => p.Kind == AgentMetricKind.CpuTotalPercent).Value);
        Assert.AreEqual(30d, points.Single(p => p.Kind == AgentMetricKind.CpuCorePercent && p.Dimension == "0,1").Value);
    }

    [TestMethod]
    public void CpuFailureKeepsAvailableDiskValuesWithoutFabricatingLatency()
    {
        PerformanceSample sample = new(null, new([new("0 C:", 125, 0, 3, null)], false));
        List<AgentMetricPoint> points = [];
        List<string> unavailable = [];
        Dictionary<string, string> failures = [];
        HostMetricCollector.AddWindowsCounters(sample, DateTimeOffset.UtcNow, points, unavailable, failures);
        Assert.AreEqual("cpu_cores", unavailable.Single());
        Assert.AreEqual(AgentMetricUnavailableSource.Error, failures["cpu_cores"]);
        Assert.HasCount(3, points);
        Assert.AreEqual(125d, points.Single(p => p.Kind == AgentMetricKind.DiskReadBytesPerSecond).Value);
        Assert.AreEqual(0d, points.Single(p => p.Kind == AgentMetricKind.DiskWriteBytesPerSecond).Value);
        Assert.AreEqual(3d, points.Single(p => p.Kind == AgentMetricKind.DiskReadLatencyMilliseconds).Value);
    }
}
