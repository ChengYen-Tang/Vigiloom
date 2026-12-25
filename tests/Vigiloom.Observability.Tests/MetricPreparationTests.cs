using Google.Protobuf;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricPreparationTests
{
    [TestMethod]
    [DataRow(Metric.DataOneofCase.Gauge, 1)]
    [DataRow(Metric.DataOneofCase.Sum, 2)]
    [DataRow(Metric.DataOneofCase.Histogram, 3)]
    [DataRow(Metric.DataOneofCase.ExponentialHistogram, 4)]
    [DataRow(Metric.DataOneofCase.Summary, 5)]
    public void PreservesWireDescriptorAndOriginalPoints(Metric.DataOneofCase kind, int code)
    {
        Metric metric = new()
        {
            Name = "duration", Description = "elapsed", Unit = "s",
            Metadata = { new OpenTelemetry.Proto.Common.V1.KeyValue { Key = "key", Value = new() { StringValue = "value" } } }
        };
        IMessage data = kind switch
        {
            Metric.DataOneofCase.Gauge => metric.Gauge = new Gauge
                { DataPoints = { new NumberDataPoint { TimeUnixNano = 200, StartTimeUnixNano = 100 } } },
            Metric.DataOneofCase.Sum => metric.Sum = new Sum
                { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Delta,
                    DataPoints = { new NumberDataPoint { TimeUnixNano = 200, StartTimeUnixNano = 100 } } },
            Metric.DataOneofCase.Histogram => metric.Histogram = new Histogram
                { AggregationTemporality = AggregationTemporality.Cumulative,
                    DataPoints = { new HistogramDataPoint { TimeUnixNano = 200, StartTimeUnixNano = 100 } } },
            Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram = new ExponentialHistogram
                { AggregationTemporality = AggregationTemporality.Delta,
                    DataPoints = { new ExponentialHistogramDataPoint { TimeUnixNano = 200, StartTimeUnixNano = 100 } } },
            Metric.DataOneofCase.Summary => metric.Summary = new Summary
                { DataPoints = { new SummaryDataPoint { TimeUnixNano = 200, StartTimeUnixNano = 100 } } },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        byte[] unknown = [0xa0, 0x06, 0x01]; // field 100, varint 1
        metric.MergeFrom(unknown);
        data.MergeFrom(unknown);
        byte[] original = metric.ToByteArray();
        Metric expected = metric.Clone();
        expected.Gauge?.DataPoints.Clear();
        expected.Sum?.DataPoints.Clear();
        expected.Histogram?.DataPoints.Clear();
        expected.ExponentialHistogram?.DataPoints.Clear();
        expected.Summary?.DataPoints.Clear();

        Assert.IsTrue(MetricIngestion.TryPrepare(new() { Resource = new() }, new(), metric, out MetricIngestion.MetricGroup? group));
        Assert.IsNotNull(group);
        Assert.AreEqual(code, (int)group.Kind);
        Assert.AreSequenceEqual(expected.ToByteArray(), group.Metadata.ToByteArray());
        MetricIngestion.MetricValue point = Assert.ContainsSingle(group.Points);
        Assert.AreEqual(200UL, point.Time);
        Assert.AreEqual(code == 1 ? 0UL : 100UL, point.Start);
        group.Metadata.Metadata[0].Value.StringValue = "changed";
        Assert.AreSequenceEqual(original, metric.ToByteArray());
    }

    [TestMethod]
    public void UnknownAndEmptyMetricsStayInvalid()
    {
        ResourceMetrics resource = new() { Resource = new() };
        Assert.IsFalse(MetricIngestion.TryPrepare(resource, new(), new Metric(), out _));
        Assert.IsFalse(MetricIngestion.TryPrepare(resource, new(), new Metric { Gauge = new() }, out _));
    }
}
