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
    private sealed record Group(ResourceMetrics Resource, ScopeMetrics Scope, ResourceIdentity Identity,
        Metric Original, MetricIngestion.MetricGroup Data);

    internal async Task<ExportResult> WriteAsync(bool isSelf, ExportMetricsServiceRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CalculateSize() > MaximumRequestBytes ||
            request.ResourceMetrics.Sum(x => x.ScopeMetrics.Sum(y => (long)y.Metrics.Count)) > MaximumGroups)
            return new(ExportStatus.Invalid, 0);
        long totalPoints = 0;
        foreach (ResourceMetrics? resource in request.ResourceMetrics)
        foreach (ScopeMetrics? scope in resource.ScopeMetrics)
        foreach (Metric? metric in scope.Metrics)
        {
            int count = MetricIngestion.Count(metric);
            if (count < 0 || (totalPoints += count) > MaximumPoints) return new(ExportStatus.Invalid, 0);
        }
        long rejected = 0;
        List<Group> groups = new();
        foreach (ResourceMetrics resource in request.ResourceMetrics)
        {
            ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity);
            foreach (ScopeMetrics scope in resource.ScopeMetrics)
            foreach (Metric metric in scope.Metrics)
            {
                int count = MetricIngestion.Count(metric);
                if (count == 0) continue;
                if (identity is null ||
                    !MetricIngestion.TryPrepare(resource, scope, metric, out MetricIngestion.MetricGroup? data) || data is null)
                    rejected += count;
                else groups.Add(new(resource, scope, identity, metric, data));
            }
        }
        ServiceKey[] keys = BatchAuthorization.Order(groups.Select(x => x.Identity));
        if (isSelf &&
            await BatchAuthorization.ObserveAsync(candidates, keys, token) is { } failure)
            return failure;
        if (groups.Count == 0) return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        BatchAuthorizationResult authorization = await BatchAuthorization.LockAsync(db, tx, isSelf, keys, token, diagnostics?.Options);
        BatchInstances? instances = authorization.Instances;
        if (instances is null) return new(ExportStatus.Retry, 0);
        DateTimeOffset received = authorization.ReceivedAt;
        int accepted = 0;
        Dictionary<Guid, HashSet<DateTimeOffset>>? changes = new();
        List<(Guid ServiceId, DiagnosticBatch Batch)> buffered = [];
        StabilityOptions? policy = authorization.Policy;
        StabilityMetricWriter? stability = null;
        bool serviceNotAuthorized = false;
        foreach (Group? group in groups)
        {
            ServiceKey key = ServiceKey.From(group.Identity);
            ServiceReceptionBinding? binding = instances.GetBinding(key);
            if (binding is null)
            { rejected += group.Data.Points.Length; serviceNotAuthorized = true; continue; }
            if (MetricIngestion.CheckTimes(group.Data, binding.ApprovedAt, received) != MetricIngestionStatus.Accepted)
            { rejected += group.Data.Points.Length; continue; }
            InstanceResolution instance = await instances.ResolveAsync(key, group.Identity.InstanceId, token);
            if (instance.Status == InstanceResolutionStatus.Busy) return new(ExportStatus.Retry, 0);
            if (instance.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            { rejected += group.Data.Points.Length; continue; }
            if (diagnostics is not null && !group.Data.Metadata.Name.StartsWith("otelcol_", StringComparison.Ordinal))
            {
                stability ??= new(db);
                await stability.RecordAsync(binding.MetricSeriesScope, binding.ServiceId, instance.InstanceId,
                    group.Resource, group.Scope, group.Data, received, policy!, token);
                // Admission is per metric. Serialize that metric alone, excluding any rejected siblings.
                ExportMetricsServiceRequest payload = new()
                {
                    ResourceMetrics = { new ResourceMetrics { Resource = group.Resource.Resource,
                        SchemaUrl = group.Resource.SchemaUrl, ScopeMetrics = { new ScopeMetrics
                        { Scope = group.Scope.Scope, SchemaUrl = group.Scope.SchemaUrl, Metrics = { group.Original } } } } }
                };
                buffered.Add((binding.ServiceId, DiagnosticBuffer.Capture(DiagnosticSignal.Metric, instance.InstanceId, payload)));
            }
            else
            {
                if (!MetricWindowRevisions.Add(changes, binding.ServiceId, group.Data)) return new(ExportStatus.Invalid, 0);
                await MetricIngestion.StageAsync(db, group.Resource, group.Scope, group.Data, instance, received, token);
            }
            accepted += group.Data.Points.Length;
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
}
