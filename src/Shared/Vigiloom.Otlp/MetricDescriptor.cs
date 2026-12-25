using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;

namespace OpenTelemetry.Proto.Metrics.V1;

// Keep unknown fields on both levels, just as Clone() followed by DataPoints.Clear() does.
// Never detach points from the input. The same export can still be used for diagnostics.
public sealed partial class Metric
{
    public Metric CloneWithoutPoints()
    {
        Metric copy = new()
        {
            Name = Name, Description = Description, Unit = Unit,
            _unknownFields = UnknownFieldSet.Clone(_unknownFields)
        };
        foreach (KeyValue attribute in Metadata) copy.Metadata.Add(attribute.Clone());
        switch (DataCase)
        {
            case DataOneofCase.Gauge: copy.Gauge = Gauge.CloneWithoutPoints(); break;
            case DataOneofCase.Sum: copy.Sum = Sum.CloneWithoutPoints(); break;
            case DataOneofCase.Histogram: copy.Histogram = Histogram.CloneWithoutPoints(); break;
            case DataOneofCase.ExponentialHistogram: copy.ExponentialHistogram = ExponentialHistogram.CloneWithoutPoints(); break;
            case DataOneofCase.Summary: copy.Summary = Summary.CloneWithoutPoints(); break;
            default: return Clone();
        }
        return copy;
    }
}

public sealed partial class Gauge
{
    internal Gauge CloneWithoutPoints() => new() { _unknownFields = UnknownFieldSet.Clone(_unknownFields) };
}

public sealed partial class Sum
{
    internal Sum CloneWithoutPoints() => new()
    {
        AggregationTemporality = AggregationTemporality, IsMonotonic = IsMonotonic,
        _unknownFields = UnknownFieldSet.Clone(_unknownFields)
    };
}

public sealed partial class Histogram
{
    internal Histogram CloneWithoutPoints() => new()
    {
        AggregationTemporality = AggregationTemporality, _unknownFields = UnknownFieldSet.Clone(_unknownFields)
    };
}

public sealed partial class ExponentialHistogram
{
    internal ExponentialHistogram CloneWithoutPoints() => new()
    {
        AggregationTemporality = AggregationTemporality, _unknownFields = UnknownFieldSet.Clone(_unknownFields)
    };
}

public sealed partial class Summary
{
    internal Summary CloneWithoutPoints() => new() { _unknownFields = UnknownFieldSet.Clone(_unknownFields) };
}
