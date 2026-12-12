using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class HttpHistogramRangeTests
{
    [TestMethod]
    public void CumulativeSamplesIncludeChangesBetweenWindows()
    {
        HttpHistogramRange.Sample[] samples = [new(1, 10, 4, 2), new(1, 20, 7, 5), new(1, 30, 12, 9), new(1, 40, 15, 12)];
        Assert.IsTrue(HttpHistogramRange.TryCalculate(samples, true, out HttpHistogramRange.Total total));
        Assert.AreEqual(11UL, total.Count);
        Assert.AreEqual(10d, total.Sum);
        Assert.AreEqual(10UL, total.From);
        Assert.AreEqual(40UL, total.To);
    }

    [TestMethod]
    public void DeltaSamplesRejectOverlappingIntervals()
    {
        HttpHistogramRange.Sample[] samples = [new(1, 10, 4, 2), new(9, 20, 7, 5)];
        Assert.IsFalse(HttpHistogramRange.TryCalculate(samples, false, out _));
    }

    [TestMethod]
    public void CumulativeSamplesRejectCounterRegression()
    {
        HttpHistogramRange.Sample[] samples = [new(1, 10, 4, 2), new(1, 20, 3, 3)];
        Assert.IsFalse(HttpHistogramRange.TryCalculate(samples, true, out _));
    }

    [TestMethod]
    public void CumulativeResetIncludesNewEpoch()
    {
        HttpHistogramRange.Sample[] samples = [new(1, 10, 4, 2), new(1, 20, 7, 5), new(25, 30, 3, 2), new(25, 40, 8, 5)];
        Assert.IsTrue(HttpHistogramRange.TryCalculate(samples, true, out HttpHistogramRange.Total total));
        Assert.AreEqual(11UL, total.Count);
        Assert.AreEqual(8d, total.Sum);
    }

    [TestMethod]
    public void RejectsSumChangesWithoutRequests()
    {
        HttpHistogramRange.Sample[] cumulative = [new(1, 10, 4, 2), new(1, 20, 4, 3)];
        HttpHistogramRange.Sample[] delta = [new(1, 10, 0, 2)];
        Assert.IsFalse(HttpHistogramRange.TryCalculate(cumulative, true, out _));
        Assert.IsFalse(HttpHistogramRange.TryCalculate(delta, false, out _));
    }
}
