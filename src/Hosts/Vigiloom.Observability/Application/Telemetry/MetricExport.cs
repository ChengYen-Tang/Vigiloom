using Google.Protobuf;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Commits all accepted metric points in an OTLP request as one transaction.</summary>
internal sealed class MetricExport(IDbContextFactory<ServiceObservabilityDbContext> contexts, ICandidateObserver candidates, DiagnosticBuffer? diagnostics = null)
{
    private const int MaximumRequestBytes = 4 * 1024 * 1024;
    private const int MaximumGroups = 256;
    private const int MaximumPoints = 10_000;
    private sealed record Group(ResourceMetrics Resource, ScopeMetrics Scope, ResourceIdentity Identity, MetricIngestion.MetricGroup Data);

    internal async Task<ExportResult> WriteAsync(Guid authenticatedSourceId, ExportMetricsServiceRequest request, CancellationToken token, byte[]? version = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (authenticatedSourceId.Version != 7 || request.CalculateSize() > MaximumRequestBytes ||
            request.ResourceMetrics.Sum(x => x.ScopeMetrics.Sum(y => (long)y.Metrics.Count)) > MaximumGroups)
            return new(ExportStatus.Invalid, 0);
        long totalPoints = 0;
        foreach (ResourceMetrics? resource in request.ResourceMetrics)
        foreach (ScopeMetrics? scope in resource.ScopeMetrics)
        foreach (Metric? metric in scope.Metrics)
        {
            int count = Count(metric);
            if (count < 0 || (totalPoints += count) > MaximumPoints) return new(ExportStatus.Invalid, 0);
        }
        long rejected = 0;
        List<Group> groups = new();
        foreach (ResourceMetrics? resource in request.ResourceMetrics)
        foreach (ScopeMetrics? scope in resource.ScopeMetrics)
        foreach (Metric? metric in scope.Metrics)
        {
            int count = Count(metric);
            if (count < 0) return new(ExportStatus.Invalid, 0);
            if (count == 0) continue;
            if (!ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity) || identity is null ||
                !MetricIngestion.TryPrepare(resource, scope, metric, out MetricIngestion.MetricGroup? data) || data is null)
                rejected += count;
            else groups.Add(new(resource, scope, identity, data));
        }
        ServiceKey[] keys = BatchAuthorization.Order(groups.Select(x => x.Identity));
        foreach (ServiceKey? key in keys)
        {
            CandidateObservation observation = version is null
                ? await candidates.ObserveAsync(authenticatedSourceId, key.Name, key.Environment, key.Name, token, key.Namespace)
                : await candidates.ObserveAsync(new AuthenticatedSource(authenticatedSourceId, version), key.Name, key.Environment, key.Name, token, key.Namespace);
            if (observation is CandidateObservation.Busy or CandidateObservation.CapacityReached)
                return new(ExportStatus.Retry, 0, TimeSpan.FromMinutes(1));
            if (observation is CandidateObservation.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        }
        if (groups.Count == 0) return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
        System.Data.Common.DbTransaction transaction = tx.GetDbTransaction();
        BatchAuthorizationResult authorization = await BatchAuthorization.LockAsync(db, tx, authenticatedSourceId, keys, token, version);
        if (authorization.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        Dictionary<ServiceKey, ServiceReceptionBinding?>? bindings = authorization.Bindings;
        if (bindings is null) return new(ExportStatus.Retry, 0);
        DateTimeOffset received = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        int accepted = 0;
        Dictionary<Guid, HashSet<DateTimeOffset>>? changes = new();
        List<(Guid ServiceId, DiagnosticBatch Batch)> buffered = [];
        StabilityOptions? policy = diagnostics is null ? null :
            await StabilityPolicy.CurrentAsync(db, diagnostics.Options, token);
        bool serviceNotAuthorized = false;
        foreach (Group? group in groups)
        {
            ServiceKey key = ServiceKey.From(group.Identity);
            ServiceReceptionBinding? binding = bindings[key];
            if (binding is null)
            { rejected += group.Data.Points.Count; serviceNotAuthorized = true; continue; }
            if (MetricIngestion.CheckTimes(group.Data, binding.ApprovedAt, received) != MetricIngestionStatus.Accepted)
            { rejected += group.Data.Points.Count; continue; }
            InstanceResolution instance = await ServiceInstanceResolver.ResolveAsync(connection, transaction, authenticatedSourceId,
                key.Name, key.Environment, group.Identity.InstanceId, token, key.Namespace);
            if (instance.Status is InstanceResolutionStatus.Busy or InstanceResolutionStatus.CapacityReached) return new(ExportStatus.Retry, 0);
            if (instance.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            { rejected += group.Data.Points.Count; continue; }
            if (diagnostics is not null && !group.Data.Metadata.Name.StartsWith("otelcol_", StringComparison.Ordinal))
            {
                await StabilityMetricWriter.RecordAsync(db, authenticatedSourceId, binding.ServiceId, instance.InstanceId,
                    group.Resource, group.Scope, group.Data, received, policy!, token);
                Metric metric = group.Data.Metadata.Clone();
                foreach (MetricIngestion.MetricValue value in group.Data.Points)
                {
                    switch (value.Message)
                    {
                        case HistogramDataPoint point: metric.Histogram.DataPoints.Add(point); break;
                        case ExponentialHistogramDataPoint point: metric.ExponentialHistogram.DataPoints.Add(point); break;
                        case SummaryDataPoint point: metric.Summary.DataPoints.Add(point); break;
                        case NumberDataPoint point when metric.Gauge is not null: metric.Gauge.DataPoints.Add(point); break;
                        case NumberDataPoint point: metric.Sum.DataPoints.Add(point); break;
                    }
                }
                ExportMetricsServiceRequest payload = new()
                {
                    ResourceMetrics = { new ResourceMetrics { Resource = group.Resource.Resource,
                        SchemaUrl = group.Resource.SchemaUrl, ScopeMetrics = { new ScopeMetrics
                        { Scope = group.Scope.Scope, SchemaUrl = group.Scope.SchemaUrl, Metrics = { metric } } } } }
                };
                buffered.Add((binding.ServiceId, new(DiagnosticSignal.Metric, instance.InstanceId, payload.ToByteArray())));
            }
            else
            {
                if (!MetricWindowRevisions.Add(changes, binding.ServiceId, group.Data)) return new(ExportStatus.Invalid, 0);
                await MetricIngestion.StageAsync(db, group.Resource, group.Scope, group.Data, instance, received, token);
            }
            accepted += group.Data.Points.Count;
        }
        if (accepted > 0)
        {
            WindowRevisionResult revision = await MetricWindowRevisions.MarkAsync(db, changes, token);
            if (revision == WindowRevisionResult.RawPruned)
                return new(ExportStatus.Partial, rejected + accepted, ServiceNotAuthorized: serviceNotAuthorized, MetricWindowPruned: true);
            if (revision == WindowRevisionResult.CapacityExceeded) return new(ExportStatus.Retry, 0);
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        if (diagnostics is not null && buffered.Count > 0)
            await diagnostics.AppendExportAsync(buffered, received, policy, token);
        return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected, ServiceNotAuthorized: serviceNotAuthorized);
    }

    private static int Count(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        _ => -1
    };
}
