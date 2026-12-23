using Vigiloom.Agent.Core.Metrics;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class NetworkRateTests
{
    [TestMethod]
    public void FirstReadEstablishesBaselineButStaleOrMissingCountersRemainIncomplete()
    {
        NetworkRateTracker tracker = new(TimeProvider.System);
        long second = TimeProvider.System.TimestampFrequency;
        TimeSpan interval = TimeSpan.FromSeconds(2);
        NetworkCounters nic = new("eth0", "eth0", 100, 200, 0, 0);

        NetworkSample first = tracker.Sample([nic], 0, interval, 0, false);
        Assert.IsFalse(first.Incomplete);
        Assert.IsNull(first.Interfaces.Single().ReceivedBytesPerSecond);
        NetworkSample next = tracker.Sample([nic with { ReceivedBytes = 125 }], second, interval, 0, false);
        Assert.IsFalse(next.Incomplete);
        Assert.AreEqual(25d, next.Interfaces.Single().ReceivedBytesPerSecond);
        Assert.IsTrue(tracker.Sample([nic], 5 * second, interval, 0, false).Incomplete);

        tracker.Reset();
        Assert.IsTrue(tracker.Sample([nic], 0, interval, 1, false).Incomplete);
        tracker.Reset();
        Assert.IsTrue(tracker.Sample([], 0, interval, 0, false).Incomplete);
    }
}
