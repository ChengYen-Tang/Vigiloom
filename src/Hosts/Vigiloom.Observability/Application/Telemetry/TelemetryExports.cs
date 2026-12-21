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

    public Task<ExportResult> LogsAsync(AuthenticatedSource? source, ExportLogsServiceRequest request, CancellationToken token) =>
        source is null or { Version.Length: 8 } ? new LogExport(contexts, candidates, logDelivery, Diagnostics).WriteAsync(source?.SourceId, request, token, source?.Version) : Task.FromResult(new ExportResult(ExportStatus.Invalid, 0));

    public Task<ExportResult> TracesAsync(AuthenticatedSource? source, ExportTraceServiceRequest request, CancellationToken token) =>
        source is null or { Version.Length: 8 } ? new TraceExport(contexts, candidates, traceTimeline, Diagnostics).WriteAsync(source?.SourceId, request, token, source?.Version) : Task.FromResult(new ExportResult(ExportStatus.Invalid, 0));

    public Task<ExportResult> MetricsAsync(AuthenticatedSource? source, ExportMetricsServiceRequest request, CancellationToken token) =>
        source is null or { Version.Length: 8 } ? new MetricExport(contexts, candidates, Diagnostics).WriteAsync(source?.SourceId, request, token, source?.Version) : Task.FromResult(new ExportResult(ExportStatus.Invalid, 0));
}
