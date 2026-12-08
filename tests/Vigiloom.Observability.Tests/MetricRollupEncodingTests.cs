using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricRollupEncodingTests
{
    private static readonly MetricWindow Window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);

    [TestMethod]
    public void GaugeSnapshotPreservesOtlpContextAndLatestSample()
    {
        Metric metric = new() { Name = "load", Gauge = new Gauge() };
        NumberDataPoint first = new() { TimeUnixNano = Window.Start + 1, AsDouble = 2 };
        NumberDataPoint last = new() { TimeUnixNano = Window.Start + 2, AsDouble = 5 };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 1, first, last), Window);
        Assert.IsNotNull(result);
        Assert.AreEqual(MetricRollupMode.GaugeSnapshot, result.Mode);
        Assert.IsFalse(result.RequiresRaw);
        ResourceMetrics decoded = ResourceMetrics.Parser.ParseFrom(result.ResultPayload);
        Assert.AreEqual("schema-resource", decoded.SchemaUrl);
        Assert.AreEqual("test", decoded.Resource.Attributes.Single().Value.StringValue);
        Assert.AreEqual("schema-scope", decoded.ScopeMetrics.Single().SchemaUrl);
        Assert.AreEqual("meter", decoded.ScopeMetrics.Single().Scope.Name);
        NumberDataPoint sample = decoded.ScopeMetrics.Single().Metrics.Single().Gauge.DataPoints.Single();
        Assert.AreEqual(Window.Start + 2, sample.TimeUnixNano);
        Assert.AreEqual(5d, sample.AsDouble);
    }

    [TestMethod]
    public void DeltaAggregateRetainsExactIntervalAndAttributes()
    {
        Metric metric = new() { Name = "requests", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true } };
        NumberDataPoint a = new() { StartTimeUnixNano = Window.Start, TimeUnixNano = Window.Start + MetricWindow.WidthNanoseconds / 2, AsInt = 7 };
        a.Attributes.Add(new KeyValue { Key = "route", Value = new AnyValue { StringValue = "orders" } });
        NumberDataPoint? b = a.Clone(); b.StartTimeUnixNano = a.TimeUnixNano; b.TimeUnixNano = Window.End; b.AsInt = 9;
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 2, a, b), Window);
        Assert.IsNotNull(result);
        Assert.AreEqual(MetricRollupMode.DeltaSum, result.Mode);
        Assert.IsFalse(result.RequiresRaw);
        NumberDataPoint point = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Sum.DataPoints.Single();
        Assert.AreEqual(16L, point.AsInt);
        Assert.AreEqual(Window.Start, point.StartTimeUnixNano);
        Assert.AreEqual(Window.End, point.TimeUnixNano);
        Assert.AreEqual("orders", point.Attributes.Single().Value.StringValue);
    }

    [TestMethod]
    public void IncompleteAggregateDoesNotCreateACompleteResult()
    {
        Metric metric = new() { Name = "requests", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta } };
        NumberDataPoint point = new() { StartTimeUnixNano = Window.Start + 1, TimeUnixNano = Window.End, AsInt = 7 };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 2, point), Window);
        Assert.IsNotNull(result);
        Assert.IsTrue(result.RequiresRaw);
        Assert.IsNull(result.ResultPayload);
        Assert.IsTrue(((MetricRollupQuality)result.QualityFlags).HasFlag(MetricRollupQuality.Gap));
        Assert.IsTrue(((MetricRollupQuality)result.QualityFlags).HasFlag(MetricRollupQuality.NoResult));
    }

    [TestMethod]
    public void UnknownPointFieldsAndExemplarsRemainProtected()
    {
        Metric metric = new() { Name = "requests", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta } };
        NumberDataPoint point = new() { StartTimeUnixNano = Window.Start, TimeUnixNano = Window.End, AsInt = 7 };
        NumberDataPoint unknown = NumberDataPoint.Parser.ParseFrom(point.ToByteArray().Concat(new byte[] { 0xa0, 0x06, 0x01 }).ToArray());
        MetricRollupSeries? unsupported = MetricRollupEncoding.Encode(Group(metric, 2, unknown), Window);
        Assert.IsNotNull(unsupported);
        Assert.IsTrue(unsupported.RequiresRaw);
        Assert.IsNull(unsupported.ResultPayload);
        Assert.IsTrue(((MetricRollupQuality)unsupported.QualityFlags).HasFlag(MetricRollupQuality.Unsupported));
        point.Exemplars.Add(new Exemplar { TimeUnixNano = Window.Start + 1, AsInt = 7 });
        MetricRollupSeries? exemplar = MetricRollupEncoding.Encode(Group(metric, 2, point), Window);
        Assert.IsNotNull(exemplar);
        Assert.IsTrue(exemplar.RequiresRaw);
        Assert.IsTrue(((MetricRollupQuality)exemplar.QualityFlags).HasFlag(MetricRollupQuality.ExemplarsRequireRaw));
    }

    [TestMethod]
    public void CumulativeResetsPreserveSnapshotsWithoutAddingThem()
    {
        Metric metric = new() { Name = "count", Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true } };
        NumberDataPoint a = new() { StartTimeUnixNano = Window.Start - 10, TimeUnixNano = Window.Start + 1, AsInt = 100 };
        NumberDataPoint b = new() { StartTimeUnixNano = Window.Start - 10, TimeUnixNano = Window.Start + 2, AsInt = 105 };
        NumberDataPoint c = new() { StartTimeUnixNano = Window.Start + 3, TimeUnixNano = Window.Start + 4, AsInt = 2 };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 2, a, b, c), Window);
        Assert.IsNotNull(result);
        Assert.AreEqual(MetricRollupMode.CumulativeSumSnapshots, result.Mode);
        Google.Protobuf.Collections.RepeatedField<NumberDataPoint> values = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Sum.DataPoints;
        CollectionAssert.AreEqual(new long[] { 100, 105, 2 }, values.Select(x => x.AsInt).ToArray());
        MetricRollupSeries? single = MetricRollupEncoding.Encode(Group(metric, 2, a), Window);
        Assert.IsNotNull(single);
        Assert.HasCount(1, ResourceMetrics.Parser.ParseFrom(single.ResultPayload).ScopeMetrics.Single().Metrics.Single().Sum.DataPoints);
    }

    [TestMethod]
    public void HistogramAggregatePreservesCountsAndBounds()
    {
        Metric metric = new() { Name = "latency", Histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta } };
        HistogramDataPoint a = new()
        { StartTimeUnixNano = Window.Start, TimeUnixNano = Window.Start + MetricWindow.WidthNanoseconds / 2,
            Count = 2, Sum = 7, Min = 1, Max = 6, ExplicitBounds = { 5 }, BucketCounts = { 1, 1 } };
        HistogramDataPoint b = new()
        { StartTimeUnixNano = a.TimeUnixNano, TimeUnixNano = Window.End,
            Count = 1, Sum = 6, Min = 6, Max = 6, ExplicitBounds = { 5 }, BucketCounts = { 0, 1 } };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 3, a, b), Window);
        Assert.IsNotNull(result);
        Assert.AreEqual(MetricRollupMode.DeltaHistogram, result.Mode);
        Assert.IsFalse(result.RequiresRaw);
        HistogramDataPoint aggregate = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Histogram.DataPoints.Single();
        Assert.AreEqual(3UL, aggregate.Count);
        Assert.AreEqual(13d, aggregate.Sum);
        Assert.AreEqual(Window.Start, aggregate.StartTimeUnixNano);
        Assert.AreEqual(Window.End, aggregate.TimeUnixNano);
        Assert.AreEqual(1d, aggregate.Min);
        Assert.AreEqual(6d, aggregate.Max);
        CollectionAssert.AreEqual(new double[] { 5 }, aggregate.ExplicitBounds.ToArray());
        CollectionAssert.AreEqual(new ulong[] { 1, 2 }, aggregate.BucketCounts.ToArray());
    }

    [TestMethod]
    public void CumulativeHistogramRetainsSnapshotsWithoutAddingCounts()
    {
        Metric metric = new() { Name = "latency", Histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative } };
        HistogramDataPoint a = new()
        { StartTimeUnixNano = Window.Start - 1, TimeUnixNano = Window.Start + 1,
            Count = 1, ExplicitBounds = { 5 }, BucketCounts = { 1, 0 } };
        HistogramDataPoint? b = new()
        { StartTimeUnixNano = a.StartTimeUnixNano, TimeUnixNano = Window.Start + 2,
            Count = 3, Sum = 8, Min = 1, Max = 6, ExplicitBounds = { 5 }, BucketCounts = { 2, 1 } };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 3, a, b), Window);
        Assert.IsNotNull(result);
        Assert.AreEqual(MetricRollupMode.CumulativeHistogramSnapshots, result.Mode);
        Assert.IsFalse(result.RequiresRaw);
        Assert.IsTrue(((MetricRollupQuality)result.QualityFlags).HasFlag(MetricRollupQuality.StatisticsUnverified));
        Google.Protobuf.Collections.RepeatedField<HistogramDataPoint> points = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Histogram.DataPoints;
        Assert.HasCount(2, points);
        Assert.AreEqual(1UL, points[0].Count);
        Assert.AreEqual(3UL, points[1].Count);
        Assert.IsFalse(points[0].HasSum);
        Assert.AreEqual(8d, points[1].Sum);
        b.BucketCounts[0] = 0;
        b.Count = 1;
        b.ClearSum(); b.ClearMin(); b.ClearMax();
        MetricRollupSeries? invalid = MetricRollupEncoding.Encode(Group(metric, 3, a, b), Window);
        Assert.IsNotNull(invalid);
        Assert.IsTrue(invalid.RequiresRaw);
        Assert.IsTrue(((MetricRollupQuality)invalid.QualityFlags).HasFlag(MetricRollupQuality.Incompatible));
    }

    [TestMethod]
    public void PlausibleHistogramKeepsQualityFlagWithoutPreventingRetention()
    {
        Metric metric = new() { Name = "latency", Histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta } };
        HistogramDataPoint point = new()
        { StartTimeUnixNano = Window.Start, TimeUnixNano = Window.End,
            Count = 4, Sum = 14, Min = 1, Max = 6, ExplicitBounds = { 5 }, BucketCounts = { 3, 1 } };
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 3, point), Window);
        Assert.IsNotNull(result);
        Assert.IsFalse(result.RequiresRaw);
        Assert.IsTrue(((MetricRollupQuality)result.QualityFlags).HasFlag(MetricRollupQuality.StatisticsUnverified));
        HistogramDataPoint aggregate = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Histogram.DataPoints.Single();
        Assert.AreEqual(4UL, aggregate.Count);
        Assert.AreEqual(14d, aggregate.Sum);
    }

    [TestMethod]
    public void SummaryQuantileSnapshotIsPreservedWithQualityFlag()
    {
        Metric metric = new() { Name = "latency", Summary = new Summary() };
        SummaryDataPoint point = new() { StartTimeUnixNano = Window.Start - 10, TimeUnixNano = Window.Start + 1, Count = 2, Sum = 10001 };
        point.QuantileValues.Add(new SummaryDataPoint.Types.ValueAtQuantile { Quantile = .5, Value = 1 });
        MetricRollupSeries? result = MetricRollupEncoding.Encode(Group(metric, 5, point), Window);
        Assert.IsNotNull(result);
        Assert.IsFalse(result.RequiresRaw);
        Assert.IsTrue(((MetricRollupQuality)result.QualityFlags).HasFlag(MetricRollupQuality.StatisticsUnverified));
        SummaryDataPoint snapshot = ResourceMetrics.Parser.ParseFrom(result.ResultPayload).ScopeMetrics.Single().Metrics.Single().Summary.DataPoints.Single();
        Assert.AreEqual(10001d, snapshot.Sum);
        Assert.AreEqual(1d, snapshot.QuantileValues.Single().Value);
    }

    private static MetricWindowGrouping.Series Group(Metric metric, byte kind, params IMessage[] points)
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        Resource resource = new() { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } } } };
        MetricContext context = new()
        { ServiceId = service, ResourcePayload = resource.ToByteArray(),
            ScopePayload = new InstrumentationScope { Name = "meter" }.ToByteArray(), MetricPayload = metric.ToByteArray(),
            ResourceSchemaUrl = "schema-resource", ScopeSchemaUrl = "schema-scope" };
        MetricPoint[] rows = points.Select(point => new MetricPoint { ServiceId = service, Kind = kind,
            PointPayload = point.ToByteArray(), Context = context }).ToArray();
        MetricWindowGrouping.Result result = MetricWindowGrouping.Group(source, service, Window, rows);
        Assert.IsFalse(result.RequiresRaw);
        return result.Series.Single();
    }
}
