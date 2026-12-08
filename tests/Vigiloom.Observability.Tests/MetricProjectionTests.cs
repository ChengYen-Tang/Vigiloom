using Google.Protobuf;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricProjectionTests
{
    private static readonly MetricWindow Window = new(100, 200);

    [TestMethod]
    public void CompleteDeltaSumUsesIntervalAggregate()
    {
        Metric metric = new() { Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true } };
        NumberDataPoint latest = new() { StartTimeUnixNano = 150, TimeUnixNano = 200, AsInt = 4 };
        IMessage[] points = [latest, new NumberDataPoint { StartTimeUnixNano = 100, TimeUnixNano = 150, AsInt = 3 }];
        MetricProjection.DeltaSum result = Assert.IsInstanceOfType<MetricProjection.DeltaSum>(MetricProjection.Reduce(metric, points, Window));
        Assert.AreEqual(7L, result.Value.Integer);
        Assert.IsFalse(result.RequiresRaw);
        Assert.AreSame(latest, points[0]);
    }

    [TestMethod]
    public void IncompleteDeltaAndOmittedExemplarsProtectInputs()
    {
        Metric metric = new() { Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta } };
        IMessage[] gap = [new NumberDataPoint { StartTimeUnixNano = 120, TimeUnixNano = 200, AsInt = 4 }];
        Assert.IsTrue(MetricProjection.Reduce(metric, gap, Window).RequiresRaw);
        NumberDataPoint point = new() { StartTimeUnixNano = 100, TimeUnixNano = 200, AsInt = 4 };
        point.Exemplars.Add(new Exemplar { TimeUnixNano = 150, AsInt = 4 });
        Assert.IsTrue(MetricProjection.Reduce(metric, [point], Window).RequiresRaw);
    }

    [TestMethod]
    public void UnsupportedTypesAndMismatchedPayloadsAlwaysProtectInputs()
    {
        Metric metric = new() { ExponentialHistogram = new ExponentialHistogram { AggregationTemporality = AggregationTemporality.Delta } };
        Assert.IsInstanceOfType<MetricProjection.Unsupported>(MetricProjection.Reduce(metric,
            [new ExponentialHistogramDataPoint { TimeUnixNano = 150 }], Window));
        Metric gauge = new() { Gauge = new Gauge() };
        Assert.IsTrue(MetricProjection.Reduce(gauge, [new HistogramDataPoint { TimeUnixNano = 150 }], Window).RequiresRaw);
    }

    [TestMethod]
    public void SnapshotIsExplicitAndMissingObservationsProtectInputs()
    {
        Metric metric = new() { Gauge = new Gauge() };
        IMessage[] points = [new NumberDataPoint { TimeUnixNano = 110, AsInt = 3 },
            new NumberDataPoint { TimeUnixNano = 190, AsInt = 4 }];
        MetricProjection.Gauge? result = Assert.IsInstanceOfType<MetricProjection.Gauge>(MetricProjection.Reduce(metric, points, Window));
        Assert.AreEqual(4L, result.Value.Latest!.AsInt);
        Assert.IsFalse(result.RequiresRaw);
        points[1] = new NumberDataPoint { TimeUnixNano = 190, Flags = 1 };
        Assert.IsTrue(MetricProjection.Reduce(metric, points, Window).RequiresRaw);
    }

    [TestMethod]
    public void UnknownMetadataAndEmbeddedPointsCannotAuthorizeReduction()
    {
        Metric metadata = new() { Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta } };
        byte[] extension = [0xa0, 0x06, 0x01];
        Metric unknown = Metric.Parser.ParseFrom(metadata.ToByteArray().Concat(extension).ToArray());
        IMessage[] points = [new NumberDataPoint { StartTimeUnixNano = 100, TimeUnixNano = 200, AsInt = 1 }];
        Assert.IsTrue(MetricProjection.Reduce(unknown, points, Window).RequiresRaw);
        metadata.Sum.DataPoints.Add(new NumberDataPoint { TimeUnixNano = 150, AsInt = 1 });
        Assert.IsTrue(MetricProjection.Reduce(metadata, points, Window).RequiresRaw);
    }

    [TestMethod]
    public void CumulativeAndHistogramModesRetainTheirTemporalMeaning()
    {
        Metric cumulative = new() { Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true } };
        IMessage[] counters = [new NumberDataPoint { StartTimeUnixNano = 50, TimeUnixNano = 110, AsInt = 3 },
            new NumberDataPoint { StartTimeUnixNano = 50, TimeUnixNano = 190, AsInt = 7 }];
        MetricProjection.CumulativeSum? snapshot = Assert.IsInstanceOfType<MetricProjection.CumulativeSum>(MetricProjection.Reduce(cumulative, counters, Window));
        Assert.AreEqual(3L, snapshot.Value.Epochs.Single().First!.AsInt);
        Assert.AreEqual(7L, snapshot.Value.Epochs.Single().Last!.AsInt);
        Assert.IsFalse(snapshot.RequiresRaw);

        Metric histogram = new() { Histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta } };
        IMessage[] points = [new HistogramDataPoint { StartTimeUnixNano = 100, TimeUnixNano = 200, Count = 0, BucketCounts = { 0 } }];
        MetricProjection.DeltaHistogram? aggregate = Assert.IsInstanceOfType<MetricProjection.DeltaHistogram>(MetricProjection.Reduce(histogram, points, Window));
        Assert.IsFalse(aggregate.RequiresRaw);
        Assert.AreEqual(0UL, aggregate.Value.Aggregate!.Count);
    }

    [TestMethod]
    public void SummaryWithUnknownQuantileWindowPreservesItsSnapshot()
    {
        Metric metric = new() { Summary = new Summary() };
        SummaryDataPoint point = new() { StartTimeUnixNano = 50, TimeUnixNano = 150, Count = 2, Sum = 10001 };
        point.QuantileValues.Add(new SummaryDataPoint.Types.ValueAtQuantile { Quantile = .5, Value = 1 });
        MetricProjection.Summary? result = Assert.IsInstanceOfType<MetricProjection.Summary>(MetricProjection.Reduce(metric, [point], Window));
        Assert.IsFalse(result.RequiresRaw);
        Assert.IsTrue(result.Value.StatisticsUnverified);
        Assert.AreEqual(1d, result.Value.Epochs.Single().Last!.QuantileValues[0].Value);
    }
}
