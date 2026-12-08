using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class GaugeWindowTests
{
    [TestMethod]
    public void LatestSamplePreservesIntegerPrecisionAndNanosecondOrder()
    {
        GaugeWindow.Result result = GaugeWindow.Reduce([
            new NumberDataPoint { TimeUnixNano = 199, AsInt = 9_007_199_254_740_993 },
            new NumberDataPoint { TimeUnixNano = 198, AsDouble = 1.5 }
        ], 100, 200);
        Assert.IsNotNull(result.Latest);
        Assert.AreEqual(NumberDataPoint.ValueOneofCase.AsInt, result.Latest.ValueCase);
        Assert.AreEqual(9_007_199_254_740_993L, result.Latest.AsInt);
        Assert.AreEqual(2, result.Inputs);
        Assert.AreEqual(198UL, result.FirstObserved);
        Assert.AreEqual(199UL, result.LastObserved);
    }

    [TestMethod]
    public void MissingOrConflictingLatestSamplesDoNotReuseEarlierValue()
    {
        GaugeWindow.Result missing = GaugeWindow.Reduce([
            new NumberDataPoint { TimeUnixNano = 101, AsInt = 42 },
            new NumberDataPoint { TimeUnixNano = 102, Flags = 1 }
        ], 100, 200);
        Assert.IsNull(missing.Latest);
        Assert.AreEqual(1, missing.Missing);

        GaugeWindow.Result conflicting = GaugeWindow.Reduce([
            new NumberDataPoint { TimeUnixNano = 101, AsInt = 42 },
            new NumberDataPoint { TimeUnixNano = 102, AsInt = 43 },
            new NumberDataPoint { TimeUnixNano = 102, AsInt = 44 }
        ], 100, 200);
        Assert.IsNull(conflicting.Latest);
        Assert.IsTrue(conflicting.AmbiguousTimestamps);
    }

    [TestMethod]
    public void InvalidValuesAndWindowBoundaryRemainVisible()
    {
        GaugeWindow.Result invalid = GaugeWindow.Reduce([new NumberDataPoint { TimeUnixNano = 100, AsDouble = double.NaN }], 100, 200);
        Assert.IsNull(invalid.Latest);
        Assert.AreEqual(1, invalid.Invalid);
        GaugeWindow.Result empty = GaugeWindow.Reduce([], 100, 200);
        Assert.IsNull(empty.Latest);
        Assert.IsNull(empty.LastObserved);
        Assert.Throws<ArgumentException>(() => GaugeWindow.Reduce([new NumberDataPoint { TimeUnixNano = 200, AsInt = 1 }], 100, 200));
        Assert.Throws<ArgumentOutOfRangeException>(() => GaugeWindow.Reduce(Enumerable.Repeat(new NumberDataPoint(), GaugeWindow.MaximumPoints + 1).ToArray(), 100, 200));
    }

    [TestMethod]
    public void MissingFlagTakesPrecedenceAndEarlierAmbiguityRemainsVisible()
    {
        GaugeWindow.Result missing = GaugeWindow.Reduce([new NumberDataPoint { TimeUnixNano = 101, Flags = 1, AsDouble = double.NaN }], 100, 200);
        Assert.AreEqual(1, missing.Missing);
        Assert.AreEqual(0, missing.Invalid);
        GaugeWindow.Result unknownFlag = GaugeWindow.Reduce([new NumberDataPoint { TimeUnixNano = 101, Flags = 2, AsInt = 1 }], 100, 200);
        Assert.AreEqual(1, unknownFlag.Invalid);
        Assert.IsNull(unknownFlag.Latest);
        GaugeWindow.Result infinite = GaugeWindow.Reduce([new NumberDataPoint { TimeUnixNano = 101, AsDouble = double.PositiveInfinity }], 100, 200);
        Assert.AreEqual(1, infinite.Invalid);
        GaugeWindow.Result earlierConflict = GaugeWindow.Reduce([
            new NumberDataPoint { TimeUnixNano = 101, AsInt = 1 },
            new NumberDataPoint { TimeUnixNano = 101, AsInt = 2 },
            new NumberDataPoint { TimeUnixNano = 102, AsInt = 3 }
        ], 100, 200);
        Assert.IsTrue(earlierConflict.AmbiguousTimestamps);
        Assert.IsNotNull(earlierConflict.Latest);
        Assert.AreEqual(3L, earlierConflict.Latest.AsInt);
    }
}
