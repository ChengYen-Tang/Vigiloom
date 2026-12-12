using OpenTelemetry.Proto.Trace.V1;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class TraceEvidence
{
    private const ulong SlowRequestNanoseconds = 1_000_000_000;

    internal static bool Failed(Span span) => span.Status?.Code == Status.Types.StatusCode.Error;

    internal static bool ShouldRetain(Span span) => Failed(span) ||
        (span.Kind == Span.Types.SpanKind.Server || span.ParentSpanId.IsEmpty) &&
        span.EndTimeUnixNano >= span.StartTimeUnixNano &&
        span.EndTimeUnixNano - span.StartTimeUnixNano >= SlowRequestNanoseconds;
}
