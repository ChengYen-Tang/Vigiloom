using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

/// <summary>A canonical, collision-checkable identity for an authenticated OTLP metric stream.</summary>
internal sealed class MetricSeriesIdentity
{
    private const int MaximumDepth = 32;
    private MetricSeriesIdentity(ReadOnlySpan<byte> encoded)
    {
        Encoded = ByteString.CopyFrom(encoded);
        Span<byte> fingerprint = stackalloc byte[32];
        SHA256.HashData(encoded, fingerprint);
        Fingerprint = ByteString.CopyFrom(fingerprint);
    }

    internal ByteString Fingerprint { get; }
    internal ByteString Encoded { get; }

    // Never use the fingerprint as a substitute for comparing the complete encoded identity.
    internal bool SameSeries(MetricSeriesIdentity other) => Encoded.Equals(other.Encoded);

    internal static bool TryCreate(Guid source, Guid service, Guid? instance, Resource resource,
        InstrumentationScope? scope, string resourceSchema, string scopeSchema, Metric metadata,
        IEnumerable<KeyValue> pointAttributes, out MetricSeriesIdentity? identity)
    {
        identity = null;
        if (source.Version != 7 || service.Version != 7 || instance is { Version: not 7 } || pointAttributes is null)
            return false;
        using MemoryStream output = new();
        using BinaryWriter writer = new(output, Encoding.UTF8, leaveOpen: true);
        WriteHeader(writer, source, service, instance);
        if (!TryWriteDescriptor(writer, resource, scope, resourceSchema, scopeSchema, metadata, out DescriptorBudget budget) ||
            !TryWritePoint(writer, pointAttributes, budget)) return false;
        identity = new(output.GetBuffer().AsSpan(0, (int)output.Length));
        return true;
    }

    internal static PreparedDescriptor? Prepare(Resource resource, InstrumentationScope? scope,
        string resourceSchema, string scopeSchema, Metric metadata)
    {
        using MemoryStream output = new();
        using BinaryWriter writer = new(output, Encoding.UTF8, leaveOpen: true);
        return TryWriteDescriptor(writer, resource, scope, resourceSchema, scopeSchema, metadata, out DescriptorBudget budget)
            ? new(output.ToArray(), budget.Attributes, budget.Bytes) : null;
    }

    private readonly record struct DescriptorBudget(int Attributes, long Bytes);

    private static bool TryWriteDescriptor(BinaryWriter writer, Resource resource, InstrumentationScope? scope,
        string resourceSchema, string scopeSchema, Metric metadata, out DescriptorBudget budget)
    {
        budget = default;
        if (resource is null || metadata is null || resourceSchema is null || scopeSchema is null) return false;
        int attributeBudget = 16_384;
        if (resource.DroppedAttributesCount != 0 || scope?.DroppedAttributesCount > 0 ||
            !ValidAttributes(resource.Attributes, 0, ref attributeBudget) || scope is not null && !ValidAttributes(scope.Attributes, 0, ref attributeBudget) ||
            !ValidAttributes(metadata.Metadata, 0, ref attributeBudget) || resource.CalculateSize() > 65_536 ||
            (scope?.CalculateSize() ?? 0) > 65_536 ||
            !PointFree(metadata) || metadata.CalculateSize() > 65_536 || resourceSchema.Length > 2048 || scopeSchema.Length > 2048 ||
            metadata.Name.Length == 0) return false;
        long remainingBytes = KnownProtobufFields.MaximumWindowBytes;
        if (KnownProtobufFields.Inspect(resource, ref remainingBytes) != KnownProtobufFields.Check.Known ||
            scope is not null && KnownProtobufFields.Inspect(scope, ref remainingBytes) != KnownProtobufFields.Check.Known ||
            KnownProtobufFields.Inspect(metadata, ref remainingBytes) != KnownProtobufFields.Check.Known) return false;
        Resource canonicalResource = resource.Clone();
        InstrumentationScope canonicalScope = scope?.Clone() ?? new InstrumentationScope();
        Metric canonicalMetric = metadata.Clone();
        canonicalMetric.Description = "";
        canonicalMetric.Metadata.Clear();
        if (!Normalize(canonicalResource.Attributes, 0) ||
            !Normalize(canonicalScope.Attributes, 0)) return false;

        // Descriptors are framed to prevent ambiguity between adjacent fields. The metric
        // is the point-free metadata saved by ingestion, including kind and temporality.
        Write(writer, canonicalResource.ToByteArray());
        Write(writer, canonicalScope.ToByteArray());
        writer.Write(resourceSchema);
        writer.Write(scopeSchema);
        Write(writer, canonicalMetric.ToByteArray());
        budget = new(attributeBudget, remainingBytes);
        return true;
    }

    private static void WriteHeader(BinaryWriter writer, Guid source, Guid service, Guid? instance)
    {
        Span<byte> guid = stackalloc byte[16];
        writer.Write((byte)1);
        source.TryWriteBytes(guid);
        writer.Write(guid);
        service.TryWriteBytes(guid);
        writer.Write(guid);
        writer.Write(instance.HasValue);
        if (instance is Guid id)
        {
            id.TryWriteBytes(guid);
            writer.Write(guid);
        }
    }

    private static bool TryWritePoint(BinaryWriter writer, IEnumerable<KeyValue> pointAttributes, DescriptorBudget budget)
    {
        KeyValue[] input = pointAttributes.Take(4097).ToArray();
        int attributeBudget = budget.Attributes;
        if (input.Length > 4096 || !ValidAttributes(input, 0, ref attributeBudget) ||
            input.Sum(static item => (long)item.CalculateSize()) > 262_144) return false;
        long byteBudget = budget.Bytes;
        KeyValueList attributes = new();
        attributes.Values.Add(input);
        if (KnownProtobufFields.Inspect(attributes, ref byteBudget) != KnownProtobufFields.Check.Known) return false;
        KeyValueList canonical = attributes.Clone();
        if (!Normalize(canonical.Values, 0)) return false;
        Write(writer, canonical.ToByteArray());
        return true;
    }

    internal sealed class PreparedDescriptor(byte[] encoded, int remainingAttributes, long remainingBytes)
    {
        internal bool TryCreate(Guid source, Guid service, Guid? instance, IEnumerable<KeyValue> pointAttributes,
            out MetricSeriesIdentity? identity)
        {
            identity = null;
            if (source.Version != 7 || service.Version != 7 || instance is { Version: not 7 }) return false;
            using MemoryStream output = new();
            using BinaryWriter writer = new(output, Encoding.UTF8, leaveOpen: true);
            WriteHeader(writer, source, service, instance);
            writer.Write(encoded);
            if (!TryWritePoint(writer, pointAttributes, new(remainingAttributes, remainingBytes))) return false;
            identity = new(output.GetBuffer().AsSpan(0, (int)output.Length));
            return true;
        }
    }

    internal static bool PointFree(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count == 0,
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Count == 0 && ValidTemporality(metric.Sum.AggregationTemporality),
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count == 0 && ValidTemporality(metric.Histogram.AggregationTemporality),
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count == 0 && ValidTemporality(metric.ExponentialHistogram.AggregationTemporality),
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Count == 0,
        _ => false
    };

    private static bool ValidTemporality(AggregationTemporality value) =>
        value is AggregationTemporality.Delta or AggregationTemporality.Cumulative;

    private static void Write(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static bool ValidAttributes(IEnumerable<KeyValue> attributes, int depth, ref int budget)
    {
        if (depth > MaximumDepth) return false;
        HashSet<string>? keys = new(StringComparer.Ordinal);
        foreach (KeyValue? item in attributes)
        {
            if (--budget < 0 || item is null || item.KeyStrindex != 0 || string.IsNullOrEmpty(item.Key) ||
                !keys.Add(item.Key) || item.Value is null || !ValidValue(item.Value, depth + 1, ref budget)) return false;
        }
        return true;
    }

    private static bool ValidValue(AnyValue value, int depth, ref int budget)
    {
        if (depth > MaximumDepth || value.ValueCase is AnyValue.ValueOneofCase.None or AnyValue.ValueOneofCase.StringValueStrindex)
            return false;
        if (value.ValueCase == AnyValue.ValueOneofCase.KvlistValue)
            return value.KvlistValue is not null && ValidAttributes(value.KvlistValue.Values, depth + 1, ref budget);
        if (value.ValueCase == AnyValue.ValueOneofCase.ArrayValue)
        {
            if (value.ArrayValue is null) return false;
            foreach (AnyValue? item in value.ArrayValue.Values)
                if (--budget < 0 || item is null || !ValidValue(item, depth + 1, ref budget)) return false;
        }
        return true;
    }

    private static bool Normalize(RepeatedField<KeyValue> attributes, int depth)
    {
        if (depth > MaximumDepth) return false;
        KeyValue[] ordered = attributes.OrderBy(attribute => attribute.Key, StringComparer.Ordinal).ToArray();
        for (int index = 0; index < ordered.Length; index++)
        {
            KeyValue? item = ordered[index];
            if (item.KeyStrindex != 0 || string.IsNullOrEmpty(item.Key) || item.Value is null ||
                index > 0 && string.Equals(ordered[index - 1].Key, item.Key, StringComparison.Ordinal) ||
                !NormalizeValue(item.Value, depth + 1)) return false;
        }
        attributes.Clear();
        attributes.Add(ordered);
        return true;
    }

    private static bool NormalizeValue(AnyValue value, int depth)
    {
        if (depth > MaximumDepth || value.ValueCase is AnyValue.ValueOneofCase.None or AnyValue.ValueOneofCase.StringValueStrindex)
            return false;
        if (value.ValueCase == AnyValue.ValueOneofCase.KvlistValue)
            return value.KvlistValue is not null && Normalize(value.KvlistValue.Values, depth + 1);
        if (value.ValueCase == AnyValue.ValueOneofCase.ArrayValue)
            return value.ArrayValue is not null && value.ArrayValue.Values.All(item => NormalizeValue(item, depth + 1));
        return true;
    }
}
