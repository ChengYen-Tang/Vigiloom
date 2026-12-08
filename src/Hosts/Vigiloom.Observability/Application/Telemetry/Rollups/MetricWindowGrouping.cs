using Google.Protobuf;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Domain.Telemetry;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

/// <summary>Identifies complete OTLP streams without treating hashes or matching payloads as unique events.</summary>
internal static class MetricWindowGrouping
{
    internal sealed record Series(MetricSeriesIdentity Identity, Guid ServiceId, Guid? InstanceId, Resource Resource, InstrumentationScope? Scope,
        string ResourceSchema, string ScopeSchema, Metric Metadata, List<IMessage> Points)
    {
        internal long InputBytes { get; set; }
    }
    internal sealed record Result(IReadOnlyList<Series> Series, bool RequiresRaw);

    internal static Result Group(Guid sourceId, Guid serviceId, MetricWindow window, IReadOnlyList<MetricPoint> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        // Fingerprints bound adversarial dictionary collisions; identity equality still uses
        // the complete encoding, so a real SHA-256 collision cannot merge two streams.
        Dictionary<ByteString, List<Series>>? groups = new();
        Dictionary<MetricContext, ParsedContext>? contexts = new();
        bool requiresRaw = false;
        foreach (MetricPoint? row in candidates)
        {
            if (row.ServiceId != serviceId || row.Context.ServiceId != serviceId) { requiresRaw = true; continue; }
            try
            {
                if (!contexts.TryGetValue(row.Context, out ParsedContext? context))
                    contexts.Add(row.Context, context = new ParsedContext(Metric.Parser.ParseFrom(row.Context.MetricPayload)));
                Metric? metric = context.Metadata;
                if (!TryParse(row.Kind, metric, row.PointPayload, out IMessage? point, out RepeatedField<KeyValue>? attributes, out ulong timestamp, out bool delta))
                { requiresRaw = true; continue; }
                if (!(delta ? MetricWindow.TryForDeltaEnd(timestamp, out MetricWindow actual) : MetricWindow.TryForSample(timestamp, out actual)))
                { requiresRaw = true; continue; }
                if (actual != window) continue;
                if (context.Resource is null)
                {
                    Resource parsedResource = Resource.Parser.ParseFrom(row.Context.ResourcePayload);
                    InstrumentationScope? parsedScope = row.Context.ScopePayload.Length == 0 ? null : InstrumentationScope.Parser.ParseFrom(row.Context.ScopePayload);
                    context.Descriptor = MetricSeriesIdentity.Prepare(parsedResource, parsedScope,
                        row.Context.ResourceSchemaUrl, row.Context.ScopeSchemaUrl, metric);
                    context.Resource = parsedResource;
                    context.Scope = parsedScope;
                }
                Resource? resource = context.Resource;
                InstrumentationScope? scope = context.Scope;
                if (context.Descriptor is not { } descriptor ||
                    !descriptor.TryCreate(sourceId, serviceId, row.InstanceId, attributes, out MetricSeriesIdentity? identity) || identity is null)
                { requiresRaw = true; continue; }
                long bytes = (long)row.PointPayload.Length + row.Context.ResourcePayload.Length + row.Context.ScopePayload.Length +
                    row.Context.MetricPayload.Length + 2L * (row.Context.ResourceSchemaUrl.Length + row.Context.ScopeSchemaUrl.Length);
                if (!groups.TryGetValue(identity.Fingerprint, out List<Series>? matches))
                    groups.Add(identity.Fingerprint, matches = []);
                Series? existing = matches.Find(candidate => candidate.Identity.SameSeries(identity));
                if (existing is not null)
                {
                    existing.Points.Add(point);
                    existing.InputBytes = checked(existing.InputBytes + bytes);
                }
                else matches.Add(new(identity, serviceId, row.InstanceId, resource, scope, row.Context.ResourceSchemaUrl,
                    row.Context.ScopeSchemaUrl, metric, [point]) { InputBytes = bytes });
            }
            catch (InvalidProtocolBufferException) { requiresRaw = true; }
        }
        return new(groups.Values.SelectMany(group => group).ToArray(), requiresRaw);
    }

    private sealed class ParsedContext(Metric metadata)
    {
        internal Metric Metadata { get; } = metadata;
        internal Resource? Resource { get; set; }
        internal InstrumentationScope? Scope { get; set; }
        internal MetricSeriesIdentity.PreparedDescriptor? Descriptor { get; set; }
    }

    internal static bool TryParse(byte kind, Metric metadata, byte[] payload, out IMessage point,
        out RepeatedField<KeyValue> attributes, out ulong timestamp, out bool delta)
    {
        delta = false;
        switch (kind)
        {
            case 1 when metadata.DataCase == Metric.DataOneofCase.Gauge:
            case 2 when metadata.DataCase == Metric.DataOneofCase.Sum:
                NumberDataPoint? number = NumberDataPoint.Parser.ParseFrom(payload);
                point = number; attributes = number.Attributes; timestamp = number.TimeUnixNano;
                delta = kind == 2 && metadata.Sum.AggregationTemporality == AggregationTemporality.Delta;
                return true;
            case 3 when metadata.DataCase == Metric.DataOneofCase.Histogram:
                HistogramDataPoint? histogram = HistogramDataPoint.Parser.ParseFrom(payload);
                point = histogram; attributes = histogram.Attributes; timestamp = histogram.TimeUnixNano;
                delta = metadata.Histogram.AggregationTemporality == AggregationTemporality.Delta;
                return true;
            case 4 when metadata.DataCase == Metric.DataOneofCase.ExponentialHistogram:
                ExponentialHistogramDataPoint? exponential = ExponentialHistogramDataPoint.Parser.ParseFrom(payload);
                point = exponential; attributes = exponential.Attributes; timestamp = exponential.TimeUnixNano;
                delta = metadata.ExponentialHistogram.AggregationTemporality == AggregationTemporality.Delta;
                return true;
            case 5 when metadata.DataCase == Metric.DataOneofCase.Summary:
                SummaryDataPoint? summary = SummaryDataPoint.Parser.ParseFrom(payload);
                point = summary; attributes = summary.Attributes; timestamp = summary.TimeUnixNano;
                return true;
            default:
                point = null!; attributes = null!; timestamp = 0; return false;
        }
    }
}
