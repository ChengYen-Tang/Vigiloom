using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class SummaryWindowTests
{
    [TestMethod]
    public void KeepsSnapshotsAndResetEpochsWithoutCombiningQuantiles()
    {
        SummaryDataPoint? first = Point(50, 110, 2, 3, 1, 2);
        SummaryDataPoint last = Point(50, 120, 2, 5, 2, 3);
        SummaryDataPoint reset = Point(125, 130, 1, 4, 4, 4);
        DistributionSnapshots.Result<SummaryDataPoint>? result = SummaryWindow.Reduce([first, last, reset], 100, 200);
        Assert.HasCount(2, result.Epochs);
        DistributionSnapshots.Epoch<SummaryDataPoint>? epoch = result.Epochs.Single(x => x.Start == 50);
        Assert.AreEqual(1d, epoch.First!.QuantileValues[0].Value);
        Assert.AreEqual(3d, epoch.Last!.QuantileValues[1].Value);
        Assert.AreEqual(4d, result.Epochs.Single(x => x.Start == 125).Last!.Sum);
        first.Sum = 99;
        Assert.AreEqual(3d, epoch.First.Sum);
        Assert.IsFalse(result.OverlappingEpochs);
    }

    [TestMethod]
    public void MissingAndAmbiguousSnapshotsDoNotHideGaps()
    {
        DistributionSnapshots.Result<SummaryDataPoint> result = SummaryWindow.Reduce([
            Point(50, 110, 2, 3, 1, 2),
            new SummaryDataPoint { StartTimeUnixNano = 50, TimeUnixNano = 120, Flags = 1 },
            Point(50, 130, 1, 2, 2, 2)
        ], 100, 200);
        Assert.AreEqual(1, result.Missing);
        Assert.IsTrue(result.CountDecreased);
        DistributionSnapshots.Result<SummaryDataPoint> tied = SummaryWindow.Reduce([Point(50, 110, 1, 1, 1, 1), Point(50, 110, 1, 2, 2, 2)], 100, 200);
        Assert.IsTrue(tied.AmbiguousTimestamps);
        Assert.IsNull(tied.Epochs.Single().First);
        Assert.IsNull(tied.Epochs.Single().Last);
    }

    [TestMethod]
    public void InvalidAndUnverifiableStatisticsAreDistinguished()
    {
        SummaryDataPoint invalid = Point(50, 110, 1, double.NaN, 3, 4);
        SummaryDataPoint incomplete = new() { StartTimeUnixNano = 50, TimeUnixNano = 120, Count = 3, Sum = 6 };
        incomplete.QuantileValues.Add(new SummaryDataPoint.Types.ValueAtQuantile { Quantile = .5, Value = 2 });
        DistributionSnapshots.Result<SummaryDataPoint> result = SummaryWindow.Reduce([invalid, incomplete], 100, 200);
        Assert.AreEqual(1, result.Invalid);
        Assert.IsTrue(result.StatisticsUnverified);
        Assert.IsNull(result.Epochs.Single().First);
    }

    [TestMethod]
    public void RecentQuantilesAreNotValidatedAgainstCumulativePopulation()
    {
        SummaryDataPoint point = Point(50, 110, 2, 10001, 1, 1);
        DistributionSnapshots.Result<SummaryDataPoint>? result = SummaryWindow.Reduce([point], 100, 200);
        Assert.AreEqual(0, result.Invalid);
        Assert.IsTrue(result.StatisticsUnverified);
        Assert.AreEqual(10001d, result.Epochs.Single().Last!.Sum);
    }

    [TestMethod]
    public void DecreasingQuantileValuesAreInvalid()
    {
        DistributionSnapshots.Result<SummaryDataPoint> result = SummaryWindow.Reduce([Point(50, 110, 2, 3, 2, 1)], 100, 200);
        Assert.AreEqual(1, result.Invalid);
        Assert.IsNull(result.Epochs.Single().Last);
    }

    private static SummaryDataPoint Point(ulong start, ulong time, ulong count, double sum, double minimum, double maximum)
    {
        SummaryDataPoint point = new() { StartTimeUnixNano = start, TimeUnixNano = time, Count = count, Sum = sum };
        point.QuantileValues.Add(new SummaryDataPoint.Types.ValueAtQuantile { Quantile = 0, Value = minimum });
        point.QuantileValues.Add(new SummaryDataPoint.Types.ValueAtQuantile { Quantile = 1, Value = maximum });
        return point;
    }
}
