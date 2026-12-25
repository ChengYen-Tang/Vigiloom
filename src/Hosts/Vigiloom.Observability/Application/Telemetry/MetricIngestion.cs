using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Application.Telemetry;

internal enum MetricIngestionStatus { Accepted, Unauthorized, Invalid, BeforeApproval, FutureTimestamp, RetiredInstance, CapacityReached, Busy, WindowPruned }

/// <summary>Persists one metric and its bounded data points for one authorized service.</summary>
internal sealed class MetricIngestion(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int MaximumContextBytes = 65_536;
    private const int MaximumPointBytes = 262_144;
    private const int MaximumMetricBytes = 4 * 1024 * 1024;

    internal async Task<MetricIngestionStatus> WriteAsync(Guid approvedServiceId, ResourceMetrics resource,
        ScopeMetrics scope, Metric metric, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(metric);
        if (approvedServiceId.Version != 7 || !ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity) || identity is null ||
            !TryPrepare(resource, scope, metric, out MetricGroup? data) || data is null) return MetricIngestionStatus.Invalid;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        InstanceResolution? binding = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), approvedServiceId,
            identity.ServiceKey, identity.Environment, identity.InstanceId, token, identity.ServiceNamespace);
        if (binding.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            return binding.Status switch
            {
                InstanceResolutionStatus.Unauthorized => MetricIngestionStatus.Unauthorized,
                InstanceResolutionStatus.Retired => MetricIngestionStatus.RetiredInstance,
                _ => MetricIngestionStatus.Busy
            };
        // ResolveAsync takes this lock for identified instances. The unidentified path
        // must use the same transaction fence as batched reception and rollup cleanup.
        if (binding.Status == InstanceResolutionStatus.Unidentified &&
            !await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), binding.Service!.ServiceId, token))
            return MetricIngestionStatus.Busy;
        DateTimeOffset received = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        MetricIngestionStatus timing = CheckTimes(data, binding.Service!.ApprovedAt, received);
        if (timing != MetricIngestionStatus.Accepted) return timing;
        Dictionary<Guid, HashSet<DateTimeOffset>>? changes = new();
        if (!MetricWindowRevisions.Add(changes, binding.Service.ServiceId, data)) return MetricIngestionStatus.Invalid;
        WindowRevisionResult revision = await MetricWindowRevisions.MarkAsync(db, changes, token);
        if (revision == WindowRevisionResult.RawPruned) return MetricIngestionStatus.WindowPruned;
        if (revision == WindowRevisionResult.CapacityExceeded) return MetricIngestionStatus.CapacityReached;
        await StageAsync(db, resource, scope, data, binding, received, token);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return MetricIngestionStatus.Accepted;
    }

    internal static bool TryPrepare(ResourceMetrics resource, ScopeMetrics scope, Metric metric, out MetricGroup? data)
    {
        data = null;
        if (resource.Resource is null || metric.CalculateSize() > MaximumMetricBytes || resource.Resource.CalculateSize() > MaximumContextBytes ||
            (scope.Scope?.CalculateSize() ?? 0) > MaximumContextBytes || resource.SchemaUrl.Length > 2048 || scope.SchemaUrl.Length > 2048)
            return false;
        int count = Count(metric);
        if (count is <= 0 or > 10_000) return false;
        data = Extract(metric, count);
        if (data.Metadata.CalculateSize() > MaximumContextBytes ||
            data.Points.Any(p => p.Message.CalculateSize() > MaximumPointBytes || p.Time == 0 || !TryTime(p.Time, out _) || p.Start > p.Time))
        { data = null; return false; }
        return true;
    }

    internal static MetricIngestionStatus CheckTimes(MetricGroup data, DateTimeOffset approvedAt, DateTimeOffset received)
    {
        if (received < approvedAt || data.Points.Any(point => TryTime(point.Time, out DateTimeOffset time) && time < approvedAt))
            return MetricIngestionStatus.BeforeApproval;
        if (data.Points.Any(point => TryTime(point.Time, out DateTimeOffset time) && time - received > TimeSpan.FromMinutes(5)))
            return MetricIngestionStatus.FutureTimestamp;
        return MetricIngestionStatus.Accepted;
    }

    internal static async Task StageAsync(ServiceObservabilityDbContext db, ResourceMetrics resource, ScopeMetrics scope,
        MetricGroup data, InstanceResolution binding, DateTimeOffset received, CancellationToken token)
    {
        MetricContext? proposed = new()
        { ServiceId = binding.Service!.ServiceId, ResourcePayload = resource.Resource.ToByteArray(),
            ScopePayload = scope.Scope?.ToByteArray() ?? [], MetricPayload = data.Metadata.ToByteArray(),
            MetricName = data.Metadata.Name.Length <= 256 ? data.Metadata.Name : null,
            ResourceSchemaUrl = resource.SchemaUrl, ScopeSchemaUrl = scope.SchemaUrl, WindowsTracked = true };
        proposed.ContentHash = TelemetryContextHash.Compute(proposed.ResourcePayload, proposed.ScopePayload,
            proposed.ResourceSchemaUrl, proposed.ScopeSchemaUrl, proposed.MetricPayload);
        MetricContext? shared = db.MetricContexts.Local.FirstOrDefault(item => Matches(item, proposed));
        if (shared is null)
        {
            List<MetricContext> candidates = await db.MetricContexts
                .FromSql($"""
                    SELECT * FROM [service].[MetricContexts] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [ServiceId] = {proposed.ServiceId} AND [ContentHash] = {proposed.ContentHash}
                    """)
                .ToListAsync(token);
            shared = candidates.FirstOrDefault(item => Matches(item, proposed)) ?? proposed;
        }
        foreach (MetricValue point in data.Points)
        {
            TryTime(point.Time, out DateTimeOffset occurred);
            db.MetricPoints.Add(new MetricPoint { ServiceId = binding.Service.ServiceId, InstanceId = binding.InstanceId,
                Context = shared, OccurredAt = occurred, ReceivedAt = received, Kind = data.Kind, PointPayload = point.Message.ToByteArray() });
        }
    }

    private static bool Matches(MetricContext left, MetricContext right) =>
        left.ServiceId == right.ServiceId && left.WindowsTracked &&
        left.ResourcePayload.AsSpan().SequenceEqual(right.ResourcePayload) &&
        left.ScopePayload.AsSpan().SequenceEqual(right.ScopePayload) &&
        left.MetricPayload.AsSpan().SequenceEqual(right.MetricPayload) &&
        left.ResourceSchemaUrl == right.ResourceSchemaUrl && left.ScopeSchemaUrl == right.ScopeSchemaUrl;

    internal static int Count(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        _ => -1
    };

    private static MetricGroup Extract(Metric metric, int count)
    {
        MetricValue[] values = new MetricValue[count];
        int index = 0;
        byte kind;
        switch (metric.DataCase)
        {
            case Metric.DataOneofCase.Gauge:
                kind = 1;
                foreach (NumberDataPoint point in metric.Gauge.DataPoints)
                    values[index++] = new(point, point.TimeUnixNano, 0);
                break;
            case Metric.DataOneofCase.Sum:
                kind = 2;
                foreach (NumberDataPoint point in metric.Sum.DataPoints)
                    values[index++] = new(point, point.TimeUnixNano, point.StartTimeUnixNano);
                break;
            case Metric.DataOneofCase.Histogram:
                kind = 3;
                foreach (HistogramDataPoint point in metric.Histogram.DataPoints)
                    values[index++] = new(point, point.TimeUnixNano, point.StartTimeUnixNano);
                break;
            case Metric.DataOneofCase.ExponentialHistogram:
                kind = 4;
                foreach (ExponentialHistogramDataPoint point in metric.ExponentialHistogram.DataPoints)
                    values[index++] = new(point, point.TimeUnixNano, point.StartTimeUnixNano);
                break;
            case Metric.DataOneofCase.Summary:
                kind = 5;
                foreach (SummaryDataPoint point in metric.Summary.DataPoints)
                    values[index++] = new(point, point.TimeUnixNano, point.StartTimeUnixNano);
                break;
            default: throw new InvalidOperationException("Unknown metric kind.");
        }
        return new(kind, metric.CloneWithoutPoints(), values);
    }

    private static bool TryTime(ulong nanos, out DateTimeOffset value)
    {
        ulong ticks = nanos / 100;
        if (ticks > (ulong)(DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks)) { value = default; return false; }
        value = DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
        return true;
    }

    internal readonly record struct MetricValue(IMessage Message, ulong Time, ulong Start);
    internal sealed record MetricGroup(byte Kind, Metric Metadata, MetricValue[] Points);
}
