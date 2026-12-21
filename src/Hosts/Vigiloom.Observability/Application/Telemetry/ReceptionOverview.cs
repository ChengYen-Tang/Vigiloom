using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Queries the latest persisted signal per application.</summary>
public interface IReceptionLogTimes
{
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token);
}

public sealed class ReceptionOverview(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    IReceptionLogTimes? remoteLogs = null, ILogger<ReceptionOverview>? logger = null)
{
    internal DiagnosticBuffer? Diagnostics { get; init; }

    internal async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> LatestByServiceAsync(Guid[] ids, CancellationToken token)
    {
        if (ids.Length > 250 || ids.Any(static id => id.Version != 7))
            throw new ArgumentException("Invalid services.", nameof(ids));
        if (ids.Length == 0) return new Dictionary<Guid, DateTimeOffset?>();

        ServiceReception[] rows;
        await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token))
            rows = await SelectReception(db, db.Services.AsNoTracking().Where(service => ids.Contains(service.Id))).ToArrayAsync(token);

        IReadOnlyDictionary<Guid, DateTimeOffset> logs = new Dictionary<Guid, DateTimeOffset>();
        if (remoteLogs is not null && rows.Length != 0)
        {
            try { logs = await remoteLogs.GetAsync(rows.Select(static row => row.Id).ToArray(), token); }
            catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                logger?.LogWarning(error, "Unable to retrieve the latest application Log times");
            }
        }

        DiagnosticBuffer? diagnostics = Diagnostics;
        Task<KeyValuePair<Guid, DateTimeOffset?>>[] pending = rows.Select(async row =>
        {
            DateTimeOffset? log = remoteLogs is null ? row.Log : logs.TryGetValue(row.Id, out DateTimeOffset time) ? time : null;
            DateTimeOffset? latest = Latest(Latest(log, row.Metric), row.Trace);
            if (diagnostics is not null)
            {
                DateTimeOffset?[] buffered = await Task.WhenAll(
                    diagnostics.LastReceivedAsync(row.Id, DiagnosticSignal.Log, token),
                    diagnostics.LastReceivedAsync(row.Id, DiagnosticSignal.Metric, token),
                    diagnostics.LastReceivedAsync(row.Id, DiagnosticSignal.Trace, token));
                latest = Latest(latest, buffered.Max());
            }
            return KeyValuePair.Create(row.Id, latest);
        }).ToArray();

        return (await Task.WhenAll(pending)).ToDictionary(static row => row.Key, static row => row.Value);
    }

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null || second > first ? second : first;

    private static IQueryable<ServiceReception> SelectReception(ServiceObservabilityDbContext db, IQueryable<MonitoredService> services) =>
        services.Select(service => new ServiceReception(service.Id,
            db.LogRecords.Where(row => row.ServiceId == service.Id).OrderByDescending(row => row.ReceivedAt).Select(row => (DateTimeOffset?)row.ReceivedAt).FirstOrDefault(),
            db.MetricPoints.Where(row => row.ServiceId == service.Id).OrderByDescending(row => row.ReceivedAt).Select(row => (DateTimeOffset?)row.ReceivedAt).FirstOrDefault(),
            db.TraceSpans.Where(row => row.ServiceId == service.Id).OrderByDescending(row => row.ReceivedAt).Select(row => (DateTimeOffset?)row.ReceivedAt).FirstOrDefault()));

    private sealed record ServiceReception(Guid Id, DateTimeOffset? Log, DateTimeOffset? Metric, DateTimeOffset? Trace);
}
