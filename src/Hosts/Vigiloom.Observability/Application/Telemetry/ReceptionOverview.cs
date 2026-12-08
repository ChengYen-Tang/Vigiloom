using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Queries the latest persisted signal per source without making a Collector health inference.</summary>
public interface IReceptionLogTimes
{
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token);
}

public sealed class ReceptionOverview(IDbContextFactory<ServiceObservabilityDbContext> contexts, IReceptionLogTimes? remoteLogs = null)
{
    public async Task<IReadOnlyList<SourceReceptionSummary>> ListAsync(int page, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, 200);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var sources = await db.Sources.AsNoTracking().OrderByDescending(x => x.RowId).Skip((page - 1) * 50).Take(50)
            .Select(x => new { x.Id, x.Name, x.RevokedAt }).ToArrayAsync(token);
        if (sources.Length == 0) return [];
        Guid[] ids = sources.Select(x => x.Id).ToArray();
        var perService = db.Services.AsNoTracking().Where(service => ids.Contains(service.SourceId)).Select(service => new
        {
            service.Id, service.SourceId,
            Log = db.LogRecords.Where(x => x.ServiceId == service.Id).OrderByDescending(x => x.ReceivedAt).Select(x => (DateTimeOffset?)x.ReceivedAt).FirstOrDefault(),
            Metric = db.MetricPoints.Where(x => x.ServiceId == service.Id).OrderByDescending(x => x.ReceivedAt).Select(x => (DateTimeOffset?)x.ReceivedAt).FirstOrDefault(),
            Trace = db.TraceSpans.Where(x => x.ServiceId == service.Id).OrderByDescending(x => x.ReceivedAt).Select(x => (DateTimeOffset?)x.ReceivedAt).FirstOrDefault()
        });
        var rows = await perService.ToArrayAsync(token);
        IReadOnlyDictionary<Guid, DateTimeOffset>? logTimes = remoteLogs is null ? null : await remoteLogs.GetAsync(rows.Select(row => row.Id).ToArray(), token);
        var received = rows.GroupBy(row => row.SourceId).ToDictionary(group => group.Key, group => new
        {
            Log = logTimes is null ? group.Max(row => row.Log) : group.Max(row => logTimes.TryGetValue(row.Id, out DateTimeOffset time) ? (DateTimeOffset?)time : null),
            Metric = group.Max(row => row.Metric), Trace = group.Max(row => row.Trace)
        });
        return sources.Select(x => new SourceReceptionSummary(x.Id, x.Name, x.RevokedAt,
            received.TryGetValue(x.Id, out var value) ? value.Log : null,
            value?.Metric, value?.Trace)).ToArray();
    }
}
