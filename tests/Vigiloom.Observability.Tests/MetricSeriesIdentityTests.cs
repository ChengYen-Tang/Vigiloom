using OpenTelemetry.Proto.Common.V1;
using Google.Protobuf;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricSeriesIdentityTests
{
    [TestMethod]
    public void AttributeOrderDoesNotChangeSeriesButValuesAndCaseDo()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        Guid instance = Guid.CreateVersion7();
        Resource resource = new() { Attributes = { Attr("host", "one"), Attr("region", "north") } };
        InstrumentationScope scope = new() { Name = "example", Attributes = { Attr("x", "1"), Attr("y", "2") } };
        Metric metric = new() { Name = "requests", Unit = "1", Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true } };
        AnyValue nested = new() { KvlistValue = new KeyValueList { Values = { Attr("b", "2"), Attr("a", "1") } } };
        KeyValue[] first = [new KeyValue { Key = "nested", Value = nested }, Attr("method", "GET")];
        Resource reorderedResource = new() { Attributes = { Attr("region", "north"), Attr("host", "one") } };
        InstrumentationScope reorderedScope = new() { Name = "example", Attributes = { Attr("y", "2"), Attr("x", "1") } };
        KeyValue[]? reordered = [ Attr("method", "GET"), new KeyValue { Key = "nested", Value = new AnyValue
            { KvlistValue = new KeyValueList { Values = { Attr("a", "1"), Attr("b", "2") } } } } ];
        MetricSeriesIdentity expected = Create(source, service, instance, resource, scope, metric, first);
        MetricSeriesIdentity equivalent = Create(source, service, instance, reorderedResource, reorderedScope, metric, reordered);
        Assert.IsTrue(expected.SameSeries(equivalent));
        Assert.AreEqual(expected.Fingerprint, equivalent.Fingerprint);
        MetricSeriesIdentity.PreparedDescriptor? descriptor =
            MetricSeriesIdentity.Prepare(reorderedResource, reorderedScope, "", "", metric);
        Assert.IsNotNull(descriptor);
        Assert.IsTrue(descriptor.TryCreate(source, service, instance, reordered, out MetricSeriesIdentity? prepared));
        Assert.IsNotNull(prepared);
        Assert.IsTrue(expected.SameSeries(prepared));
        Assert.AreEqual(expected.Fingerprint, prepared.Fingerprint);
        Assert.IsFalse(descriptor.TryCreate(source, service, instance, [Attr("duplicate", "1"), Attr("duplicate", "2")], out _));

        reordered[0].Value.StringValue = "get";
        Assert.IsFalse(expected.SameSeries(Create(source, service, instance, reorderedResource, reorderedScope, metric, reordered)));
        Assert.IsTrue(expected.SameSeries(equivalent), "Mutating input after construction must not change an existing identity.");
    }

    [TestMethod]
    public void SourcesUnitsAndSumSemanticsAreSeparate()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        Resource resource = new();
        Metric metric = new() { Name = "requests", Unit = "1", Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true } };
        MetricSeriesIdentity original = Create(source, service, null, resource, null, metric, []);
        Assert.IsFalse(original.SameSeries(Create(Guid.CreateVersion7(), service, null, resource, null, metric, [])));
        Metric? differentUnit = metric.Clone(); differentUnit.Unit = "ms";
        Assert.IsFalse(original.SameSeries(Create(source, service, null, resource, null, differentUnit, [])));
        Metric? differentTemporality = metric.Clone(); differentTemporality.Sum.AggregationTemporality = AggregationTemporality.Delta;
        Assert.IsFalse(original.SameSeries(Create(source, service, null, resource, null, differentTemporality, [])));
        Metric? differentMonotonicity = metric.Clone(); differentMonotonicity.Sum.IsMonotonic = false;
        Assert.IsFalse(original.SameSeries(Create(source, service, null, resource, null, differentMonotonicity, [])));
        Metric? differentDescription = metric.Clone();
        differentDescription.Description = "new description";
        differentDescription.Metadata.Add(Attr("hint", "changed"));
        Assert.IsTrue(original.SameSeries(Create(source, service, null, resource, new InstrumentationScope(), differentDescription, [])));
        Metric unknownExtension = Metric.Parser.ParseFrom(metric.ToByteArray().Concat(new byte[] { 0xa0, 0x06, 0x01 }).ToArray());
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, resource, null, "", "", unknownExtension, [], out _),
            "Unknown protocol fields must not be silently merged into a known series.");
    }

    [TestMethod]
    public void AmbiguousAttributesAndIncompleteResourceAreRejected()
    {
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        Metric metric = new() { Name = "load", Gauge = new Gauge() };
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", metric,
            [Attr("x", "1"), Attr("x", "2")], out _));
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", metric,
            [null!], out _));
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", metric,
            Enumerable.Range(0, 4097).Select(i => Attr($"key-{i}", "value")), out _));
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", metric,
            [Attr("large", new string('x', 262_145))], out _));
        AnyValue? deep = new() { StringValue = "value" };
        for (int i = 0; i < 40; i++) deep = new AnyValue { ArrayValue = new ArrayValue { Values = { deep } } };
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", metric,
            [new KeyValue { Key = "deep", Value = deep }], out _));
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource { DroppedAttributesCount = 1 }, null, "", "", metric, [], out _));
        Metric withPoints = metric.Clone(); withPoints.Gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = 1 });
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", withPoints, [], out _));
        Metric unspecified = new() { Name = "requests", Sum = new Sum() };
        Assert.IsFalse(MetricSeriesIdentity.TryCreate(source, service, null, new Resource(), null, "", "", unspecified, [], out _));
    }

    private static KeyValue Attr(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static MetricSeriesIdentity Create(Guid source, Guid service, Guid? instance, Resource resource,
        InstrumentationScope? scope, Metric metric, IEnumerable<KeyValue> attributes)
    {
        Assert.IsTrue(MetricSeriesIdentity.TryCreate(source, service, instance, resource, scope, "", "", metric, attributes, out MetricSeriesIdentity? result));
        Assert.IsNotNull(result);
        return result;
    }
}
