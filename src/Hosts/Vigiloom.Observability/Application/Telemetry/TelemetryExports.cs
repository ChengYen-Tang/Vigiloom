using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Stability;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Transport-neutral OTLP operations; only the internal Self endpoint supplies a trusted source.</summary>
public sealed class TelemetryExports(IDbContextFactory<ServiceObservabilityDbContext> contexts, ICandidateObserver candidates,
    IApplicationLogDelivery logDelivery, ITraceTimelineSink? traceTimeline = null)
{
    internal DiagnosticBuffer? Diagnostics { get; init; }

    public Task<ExportResult> LogsAsync(bool isSelf, ExportLogsServiceRequest request, CancellationToken token) =>
        new LogExport(contexts, candidates, logDelivery, Diagnostics).WriteAsync(isSelf, request, token);

    public Task<ExportResult> TracesAsync(bool isSelf, ExportTraceServiceRequest request, CancellationToken token) =>
        new TraceExport(contexts, candidates, traceTimeline, Diagnostics).WriteAsync(isSelf, request, token);

    public Task<ExportResult> MetricsAsync(bool isSelf, ExportMetricsServiceRequest request, CancellationToken token) =>
        new MetricExport(contexts, candidates, Diagnostics).WriteAsync(isSelf, request, token);
}
