using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed class IncidentEvidenceWorker(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    DiagnosticBuffer? buffer, StabilityOptions options, TimeProvider clock, IEnumerable<IHealthTransitionSink> sinks,
    ILogger<IncidentEvidenceWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (buffer is null) return;
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(20), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await CollectAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not collect incident evidence: {ErrorType}", error.GetType().Name);
            }
        }
    }

    internal async Task CollectAsync(CancellationToken token)
    {
        if (buffer is null) return;
        await using ServiceObservabilityDbContext read = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(read, token);
        StabilityOptions policy = await StabilityPolicy.CurrentAsync(read, options, token);
        DateTimeOffset oldest = FloorMinute(now.AddMinutes(-policy.BufferMinutes));
        DateTimeOffset newest = FloorMinute(now.AddMinutes(-1));
        await PublishMetricTransitionsAsync(read, now, oldest, newest, policy, token);
        DateTimeOffset firstIncident = oldest.AddMinutes(-policy.AfterMinutes);
        Incident[] intervals = await HealthIntervalHistory.Read(read)
            .Where(x => (x.State == EvaluatedHealth.Degraded || x.State == EvaluatedHealth.Unhealthy) &&
                (x.Interval.EndedAt == null || x.Interval.EndedAt >= firstIncident))
            .Select(x => new Incident(x.Target.ServiceId, x.Interval.StartedAt, x.Interval.EndedAt))
            .ToArrayAsync(token);
        Incident[] metricIncidents = await read.StabilityMetrics.AsNoTracking()
            .Where(x => !x.Daily && x.Abnormal && x.Start >= firstIncident && x.Start < newest)
            .Select(x => new Incident(x.ServiceId, x.Start, x.Start.AddMinutes(1))).Distinct().ToArrayAsync(token);
        foreach (IGrouping<Guid, Incident> service in intervals.Concat(metricIncidents).GroupBy(x => x.ServiceId))
        {
            HashSet<DateTimeOffset> minutes = [];
            foreach (Incident interval in service)
            {
                DateTimeOffset start = FloorMinute(interval.StartedAt.AddMinutes(-policy.BeforeMinutes));
                DateTimeOffset end = interval.EndedAt?.AddMinutes(policy.AfterMinutes) ?? newest;
                for (DateTimeOffset minute = start < oldest ? oldest : start; minute <= end && minute < newest;
                    minute = minute.AddMinutes(1))
                    minutes.Add(minute);
            }

            DateTimeOffset[] captured = await read.IncidentEvidence.AsNoTracking()
                .Where(x => x.ServiceId == service.Key && x.Signal == 0 && x.Minute >= oldest && x.Minute < newest)
                .Select(x => x.Minute).ToArrayAsync(token);
            minutes.ExceptWith(captured);
            foreach (DateTimeOffset minute in minutes.Order())
            {
                IReadOnlyList<DiagnosticBatch> batches = await buffer.ReadMinuteAsync(service.Key, minute, token);
                await SaveAsync(service.Key, minute, batches, token);
            }
        }
    }

    private async Task PublishMetricTransitionsAsync(ServiceObservabilityDbContext read, DateTimeOffset now, DateTimeOffset oldest,
        DateTimeOffset newest, StabilityOptions policy, CancellationToken token)
    {
        Guid[] services = await read.StabilityMetrics.AsNoTracking().Where(x => !x.Daily && x.Start >= oldest && x.Start < newest)
            .Select(x => x.ServiceId)
            .Union(read.StabilityServiceStates.AsNoTracking().Where(x => x.Causes != 0).Select(x => x.ServiceId))
            .ToArrayAsync(token);
        foreach (Guid serviceId in services)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), serviceId, token))
                continue;
            MonitoredService? service = await db.Services.AsNoTracking().SingleOrDefaultAsync(x => x.Id == serviceId && x.RevokedAt == null &&
                x.ArchivedAt == null, token);
            if (service is null) continue;
            // Recheck the latest settled minute for late arrivals without reopening a superseded alert.
            StabilityServiceState? state = await db.StabilityServiceStates.SingleOrDefaultAsync(x => x.ServiceId == serviceId, token);
            DateTimeOffset start = state?.EvaluatedAt ?? oldest;
            if (start < oldest) start = oldest;
            StabilityMetric[] minutes = await db.StabilityMetrics.AsNoTracking().Where(x =>
                !x.Daily && x.ServiceId == serviceId && x.Start >= start && x.Start < newest &&
                (x.InstanceId == null || db.Instances.Any(instance => instance.Id == x.InstanceId && instance.RetiredAt == null)))
                .ToArrayAsync(token);
            if (state is null)
            {
                if (minutes.Length == 0) continue;
                state = new() { ServiceId = serviceId, EvaluatedAt = start };
                db.StabilityServiceStates.Add(state);
            }
            Dictionary<Guid, StabilityThresholds> causes = state.InstanceCausesJson is string json
                ? JsonSerializer.Deserialize<Dictionary<Guid, StabilityThresholds>>(json)! : [];
            // An explicitly retired or removed instance no longer participates in this service.
            Guid[] previousIds = causes.Keys.Where(id => id != Guid.Empty).ToArray();
            bool removedInstanceCause = false;
            if (previousIds.Length > 0)
            {
                Guid[] activeIds = await db.Instances.AsNoTracking().Where(x => x.ServiceId == serviceId &&
                    x.RetiredAt == null && previousIds.Contains(x.Id)).Select(x => x.Id).ToArrayAsync(token);
                HashSet<Guid> active = [.. activeIds];
                foreach (Guid id in previousIds)
                    if (!active.Contains(id)) removedInstanceCause |= causes.Remove(id);
            }
            StabilityThresholds enabled = policy.EnabledThresholds;
            foreach (Guid id in causes.Keys.ToArray())
            {
                StabilityThresholds retained = causes[id] & enabled;
                if (retained == StabilityThresholds.None) causes.Remove(id);
                else causes[id] = retained;
            }
            DateTimeOffset? removalObservedAt = removedInstanceCause ? await DiscoveryTransaction.NowAsync(db, token) : null;
            foreach (IGrouping<DateTimeOffset, StabilityMetric> minute in minutes.GroupBy(x => x.Start).OrderBy(x => x.Key))
            {
                state.EvaluatedAt = minute.Key;
                foreach (StabilityMetric row in minute)
                {
                    (StabilityThresholds observed, StabilityThresholds exceeded) = policy.Evaluate(row.Requests,
                        row.RequestsWithStatus, row.Errors, row.Seconds, row.PeakCpu, row.PeakMemory);
                    Guid instanceKey = row.InstanceId.GetValueOrDefault();
                    StabilityThresholds retained = causes.GetValueOrDefault(instanceKey);
                    if (!row.Incomplete) retained &= ~observed;
                    StabilityThresholds current = retained | exceeded;
                    if (current == StabilityThresholds.None) causes.Remove(instanceKey);
                    else causes[instanceKey] = current;
                }
                await RecordTransitionAsync(minute.Key);
            }
            if (minutes.Length == 0) await RecordTransitionAsync(now);
            state.InstanceCausesJson = causes.Count > 0 ? JsonSerializer.Serialize(causes) : null;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);

            async Task RecordTransitionAsync(DateTimeOffset observedAt)
            {
                bool wasAbnormal = state.Causes != 0;
                state.Causes = (byte)causes.Values.Aggregate(StabilityThresholds.None, (all, cause) => all | cause);
                bool abnormal = state.Causes != 0;
                if (wasAbnormal == abnormal) return;
                DateTimeOffset transitionAt = removalObservedAt is DateTimeOffset removal && observedAt < removal ? removal : observedAt;
                long previous = state.Generation;
                state.Generation++;
                HealthTransition transition = new(service.Id, service.Id, null, state.Generation,
                    abnormal ? ServiceHealthState.Degraded : ServiceHealthState.Healthy, transitionAt,
                    service.DisplayName, service.Environment, previous) { FromMetrics = true };
                foreach (IHealthTransitionSink sink in sinks)
                    await sink.RecordAsync(transition, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
            }
        }
    }

    private async Task SaveAsync(Guid serviceId, DateTimeOffset minute, IReadOnlyList<DiagnosticBatch> batches,
        CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), serviceId, token))
            return;
        if (!await db.Services.AnyAsync(x => x.Id == serviceId && x.RevokedAt == null, token) ||
            await db.IncidentEvidence.AnyAsync(x => x.ServiceId == serviceId && x.Minute == minute && x.Signal == 0, token))
            return;

        Guid[] ids = batches.Where(x => x.InstanceId.HasValue).Select(x => x.InstanceId!.Value).Distinct().ToArray();
        Guid[] existing = await db.Instances.Where(x => ids.Contains(x.Id) && x.ServiceId == serviceId)
            .Select(x => x.Id).ToArrayAsync(token);
        HashSet<Guid> instances = [.. existing];
        // One marker per captured minute coordinates replicas and represents minutes with missing evidence.
        db.IncidentEvidence.Add(new() { ServiceId = serviceId, Minute = minute,
            Payload = [batches.Count == 0 || batches.Count >= options.BatchesPerMinute || batches.Any(x => x.Payload.Length == 0) ? (byte)1 : (byte)0] });
        foreach (DiagnosticBatch batch in batches)
        {
            if (batch.Payload.Length == 0 || batch.InstanceId is Guid instance && !instances.Contains(instance)) continue;
            (DateTimeOffset? first, DateTimeOffset? last) = batch.Signal == DiagnosticSignal.Log && batch.ReceivedAt is DateTimeOffset received
                ? LogIngestion.TimeRange(batch.Payload, received) : (null, null);
            db.IncidentEvidence.Add(new() { ServiceId = serviceId, Minute = minute, InstanceId = batch.InstanceId,
                ReceivedAt = batch.ReceivedAt, FirstLogAt = first, LastLogAt = last,
                Signal = (byte)batch.Signal, Payload = batch.Payload });
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    internal static DateTimeOffset FloorMinute(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds() / 60 * 60);

    private sealed record Incident(Guid ServiceId, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);
}
