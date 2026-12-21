using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Application.Health;

namespace Vigiloom.Observability.Application;

/// <summary>Read-only service identity and instance information, without management credentials.</summary>
public interface IApplicationLogOverview
{
    Task<DateTimeOffset?> LastReceivedAsync(Guid serviceId, CancellationToken token);
}

public sealed class ServiceDetailsReader(IDbContextFactory<ServiceObservabilityDbContext> contexts, IApplicationLogOverview? remoteLogs = null)
{
    internal DiagnosticBuffer? Diagnostics { get; init; }
    private const int PageSize = 50;

    public async Task<ServiceDetails?> ReadAsync(Guid id, CancellationToken token)
    {
        if (id.Version != 7) throw new ArgumentException("Invalid service identifier.", nameof(id));
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        ServiceDetails? result = await db.Services.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new ServiceDetails(x.Id, x.DisplayName, x.ServiceKey, x.ServiceNamespace, x.Environment, x.ApprovedAt, x.RevokedAt != null,
                db.Sources.Any(source => source.Id == x.SourceId && source.RevokedAt != null),
                db.LogRecords.Where(log => log.ServiceId == x.Id).Max(log => (DateTimeOffset?)log.ReceivedAt),
                db.MetricPoints.Where(metric => metric.ServiceId == x.Id).Max(metric => (DateTimeOffset?)metric.ReceivedAt),
                db.TraceSpans.Where(span => span.ServiceId == x.Id).Max(span => (DateTimeOffset?)span.ReceivedAt), default))
            .SingleOrDefaultAsync(token);
        if (result is null) return null;
        var retention = await db.TelemetryRetentionSettings.AsNoTracking().Where(x => x.Slot == 1)
            .Select(x => new { x.LogDays, x.TraceDays, x.HealthDays }).SingleOrDefaultAsync(token);
        DateTimeOffset? log = remoteLogs is null ? result.LastLogReceivedAt : await remoteLogs.LastReceivedAsync(id, token);
        DateTimeOffset? trace = result.LastTraceReceivedAt;
        DateTimeOffset? metric = result.LastMetricReceivedAt;
        if (Diagnostics is not null)
        {
            Task<DateTimeOffset?>[] recent = [
                Diagnostics.LastReceivedAsync(id, DiagnosticSignal.Log, token),
                Diagnostics.LastReceivedAsync(id, DiagnosticSignal.Trace, token),
                Diagnostics.LastReceivedAsync(id, DiagnosticSignal.Metric, token)
            ];
            DateTimeOffset?[] received = await Task.WhenAll(recent);
            log = Latest(log, received[0]);
            trace = Latest(trace, received[1]);
            metric = Latest(metric, received[2]);
        }
        return result with { LastLogReceivedAt = log, LastTraceReceivedAt = trace, LastMetricReceivedAt = metric,
            ServerTime = await DiscoveryTransaction.NowAsync(db, token),
            LogRetentionDays = retention?.LogDays ?? 14, TraceRetentionDays = retention?.TraceDays ?? 7, HealthRetentionDays = retention?.HealthDays ?? 365 };
    }

    private static DateTimeOffset? Latest(DateTimeOffset? stored, DateTimeOffset? buffered) =>
        stored is null || buffered > stored ? buffered : stored;

    public async Task<ServiceInstancePage?> InstancesAsync(Guid id, int page, CancellationToken token)
    {
        if (id.Version != 7 || page is < 1 or > 1000) throw new ArgumentException("Invalid service or page.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        if (!await db.Services.AsNoTracking().AnyAsync(x => x.Id == id, token)) return null;
        ServiceInstanceDetails[] rows = await db.Instances.AsNoTracking().Where(x => x.ServiceId == id)
            .OrderBy(x => x.RowId).Skip((page - 1) * PageSize).Take(PageSize + 1)
            .Select(x => new ServiceInstanceDetails(x.Id, x.ExternalInstanceId, x.CreatedAt, x.RetiredAt != null))
            .ToArrayAsync(token);
        HealthStatusReader.OverviewStatus? status = (await new HealthStatusReader(contexts)
            .ReadManyAsync([id], token, includeDependencies: true)).GetValueOrDefault(id);
        return new ServiceInstancePage(rows.Take(PageSize).Select(item =>
        {
            ServiceInstanceDetails result = item with { Health = status?.InstanceStates?.GetValueOrDefault(item.Id) };
            if (!item.Retired && status?.Dependencies?.TryGetValue(item.Id, out (DateTimeOffset At, DependencyCheck[] Checks) snapshot) == true)
                result = result with { Dependencies = snapshot.Checks, CheckedAt = snapshot.At };
            return result;
        }).ToArray(), rows.Length > PageSize);
    }
}
