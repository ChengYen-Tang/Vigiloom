using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricWindowGroupingTests
{
    [TestMethod]
    public void GroupsCanonicalAttributesWithoutDiscardingDuplicatePoints()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        Guid instance = Guid.CreateVersion7();
        MetricWindow window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);
        Metric metric = new() { Name = "load", Gauge = new Gauge() };
        NumberDataPoint first = new() { TimeUnixNano = window.Start + 10, AsInt = 3 };
        first.Attributes.Add(Attribute("a", "1"));
        first.Attributes.Add(Attribute("b", "2"));
        NumberDataPoint reordered = first.Clone();
        reordered.Attributes.Clear();
        reordered.Attributes.Add(Attribute("b", "2"));
        reordered.Attributes.Add(Attribute("a", "1"));
        MetricPoint[] rows = [ Row(service, instance, metric, first), Row(service, instance, metric, reordered),
            Row(service, Guid.CreateVersion7(), metric, first) ];
        MetricWindowGrouping.Result result = MetricWindowGrouping.Group(source, service, window, rows);
        Assert.IsFalse(result.RequiresRaw);
        Assert.HasCount(2, result.Series);
        Assert.AreEqual(2, result.Series.Max(x => x.Points.Count));
        Assert.AreEqual(3, result.Series.Sum(x => x.Points.Count));
    }

    [TestMethod]
    public void DistinctSimilarAttributeValuesRemainDistinctSeries()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        MetricWindow window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);
        Metric metric = new() { Name = "load", Gauge = new Gauge() };
        List<MetricPoint> rows = new();
        for (int value = 0; value < 256; value++)
        {
            string label = string.Concat(Enumerable.Range(0, 8).Select(bit => (value & 1 << bit) == 0 ? "Aa" : "BB"));
            NumberDataPoint point = new() { TimeUnixNano = window.Start + 10, AsInt = 3 };
            point.Attributes.Add(Attribute("label", label));
            rows.Add(Row(service, null, metric, point));
        }
        MetricWindowGrouping.Result result = MetricWindowGrouping.Group(source, service, window, rows);
        Assert.IsFalse(result.RequiresRaw);
        Assert.HasCount(256, result.Series);
    }

    [TestMethod]
    public void ClassifiesBoundaryByMetricTemporalityUsingNanoseconds()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        MetricWindow window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);
        Metric gauge = new() { Name = "gauge", Gauge = new Gauge() };
        Metric delta = new() { Name = "delta", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta } };
        MetricPoint[] rows = [
            Row(service, null, gauge, new NumberDataPoint { TimeUnixNano = window.Start, AsInt = 1 }),
            Row(service, null, gauge, new NumberDataPoint { TimeUnixNano = window.End, AsInt = 2 }),
            Row(service, null, delta, new NumberDataPoint { StartTimeUnixNano = window.Start - 1, TimeUnixNano = window.Start, AsInt = 3 }),
            Row(service, null, delta, new NumberDataPoint { StartTimeUnixNano = window.Start, TimeUnixNano = window.Start + 1, AsInt = 4 }) ];
        MetricWindowGrouping.Result result = MetricWindowGrouping.Group(source, service, window, rows);
        Assert.IsFalse(result.RequiresRaw);
        Assert.HasCount(2, result.Series);
        Assert.AreEqual(2, result.Series.Sum(x => x.Points.Count));
        Assert.AreEqual(1L, ((NumberDataPoint)result.Series.Single(x => x.Metadata.Name == "gauge").Points.Single()).AsInt);
        Assert.AreEqual(4L, ((NumberDataPoint)result.Series.Single(x => x.Metadata.Name == "delta").Points.Single()).AsInt);
    }

    [TestMethod]
    public void InvalidOrUnidentifiableCandidateRequiresRawProtection()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        MetricWindow window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);
        MetricPoint? row = Row(service, null, new Metric { Name = "gauge", Gauge = new Gauge() },
            new NumberDataPoint { TimeUnixNano = window.Start + 1, AsInt = 1 });
        row.PointPayload = [0xff];
        MetricWindowGrouping.Result invalid = MetricWindowGrouping.Group(source, service, window, [row]);
        Assert.IsTrue(invalid.RequiresRaw);
        Assert.IsEmpty(invalid.Series);
        row = Row(service, null, new Metric { Gauge = new Gauge() }, new NumberDataPoint { TimeUnixNano = window.Start + 1, AsInt = 1 });
        Assert.IsTrue(MetricWindowGrouping.Group(source, service, window, [row]).RequiresRaw);
        row = Row(service, null, new Metric { Name = "gauge", Gauge = new Gauge() },
            new NumberDataPoint { TimeUnixNano = window.Start + 1, AsInt = 1 });
        row.Context.ScopePayload = [0xff];
        MetricWindowGrouping.Result repeatedInvalidContext = MetricWindowGrouping.Group(source, service, window, [row, row]);
        Assert.IsTrue(repeatedInvalidContext.RequiresRaw);
        Assert.IsEmpty(repeatedInvalidContext.Series);
    }

    [TestMethod]
    public void UnknownPointExtensionRemainsProtectedAfterGroupingAndProjection()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        MetricWindow window = new(MetricWindow.WidthNanoseconds, 2 * MetricWindow.WidthNanoseconds);
        Metric metric = new() { Name = "gauge", Gauge = new Gauge() };
        byte[] bytes = new NumberDataPoint { TimeUnixNano = window.Start + 1, AsInt = 1 }.ToByteArray();
        NumberDataPoint extended = NumberDataPoint.Parser.ParseFrom(bytes.Concat(new byte[] { 0xa0, 0x06, 0x01 }).ToArray());
        MetricWindowGrouping.Result groups = MetricWindowGrouping.Group(source, service, window, [Row(service, null, metric, extended)]);
        Assert.IsFalse(groups.RequiresRaw);
        MetricWindowGrouping.Series series = groups.Series.Single();
        Assert.IsTrue(MetricProjection.Reduce(series.Metadata,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(series.Points), window).RequiresRaw);
    }

    private static KeyValue Attribute(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static MetricPoint Row(Guid service, Guid? instance, Metric metadata, NumberDataPoint point)
    {
        Resource resource = new() { Attributes = { Attribute("service.name", "test") } };
        return new MetricPoint { ServiceId = service, InstanceId = instance, Kind = metadata.DataCase == Metric.DataOneofCase.Gauge ? (byte)1 : (byte)2,
            PointPayload = point.ToByteArray(), Context = new MetricContext { ServiceId = service, ResourcePayload = resource.ToByteArray(),
                ScopePayload = [], MetricPayload = metadata.ToByteArray(), ResourceSchemaUrl = "", ScopeSchemaUrl = "" } };
    }
}
