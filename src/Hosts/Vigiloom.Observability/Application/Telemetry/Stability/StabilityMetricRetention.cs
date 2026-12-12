using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed class StabilityMetricRetention(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal async Task RunAsync(CancellationToken token)
    {
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        TelemetryRetentionSetting policy = await db.TelemetryRetentionSettings.AsNoTracking().SingleAsync(x => x.Slot == 1, token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        DateTimeOffset compactBefore = new(now.UtcDateTime.Date.AddDays(-2));
        DateTimeOffset keepMetrics = now.AddDays(-policy.MetricRollupDays);
        IQueryable<StabilityMetric> pending = PendingMinutes(db).Where(x => x.Start < compactBefore && x.Start >= keepMetrics);
        DateTimeOffset? first = await pending
            .MinAsync(x => (DateTimeOffset?)x.Start, token);
        for (DateTimeOffset day = new(first.GetValueOrDefault(compactBefore).UtcDateTime.Date); day < compactBefore; day = day.AddDays(1))
        {
            Guid[] services = await pending.Where(x => x.Start >= day && x.Start < day.AddDays(1))
                .Select(x => x.ServiceId).Distinct().ToArrayAsync(token);
            foreach (Guid serviceId in services) await CompactAsync(serviceId, day, token);
        }

        await DeleteInBatchesAsync(db.StabilityMetrics, db.StabilityMetrics.Where(x =>
            x.Daily ? x.Start.AddDays(1) <= keepMetrics : x.Start.AddMinutes(1) <= keepMetrics), token);
        DateTimeOffset keepCursor = now.AddDays(-2);
        await DeleteInBatchesAsync(db.StabilityMetricCursors, db.StabilityMetricCursors.Where(x => x.LastAt < keepCursor), token);
        DateTimeOffset keepTrace = now.AddDays(-policy.TraceDays);
        DateTimeOffset keepLog = now.AddDays(-policy.LogDays);
        DateTimeOffset keepMarker = new(Math.Min(keepTrace.Ticks, Math.Min(keepLog.Ticks, keepMetrics.Ticks)), TimeSpan.Zero);
        await DeleteInBatchesAsync(db.IncidentEvidence, db.IncidentEvidence.Where(x =>
            x.Signal == (byte)DiagnosticSignal.Trace && x.Minute < keepTrace ||
            x.Signal == (byte)DiagnosticSignal.Log && x.Minute < keepLog ||
            x.Signal == (byte)DiagnosticSignal.Metric && x.Minute < keepMetrics ||
            x.Signal == 0 && x.Minute < keepMarker), token);
    }

    private async Task CompactAsync(Guid serviceId, DateTimeOffset day, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), serviceId, token))
            return;
        DateTimeOffset next = day.AddDays(1);
        StabilityMetric[] minutes = await PendingMinutes(db).Where(x => x.ServiceId == serviceId &&
            x.Start >= day && x.Start < next).OrderBy(x => x.Start).ToArrayAsync(token);
        if (minutes.Length == 0) return;
        HashSet<DateTimeOffset> abnormalStarts = minutes.Where(x => x.Abnormal).Select(x => x.Start).ToHashSet();
        (DateTimeOffset Start, DateTimeOffset? End)[] health = await HealthIntervalHistory.Read(db)
            .Where(x => x.Target.ServiceId == serviceId && (x.State == EvaluatedHealth.Degraded || x.State == EvaluatedHealth.Unhealthy) &&
                x.Interval.StartedAt < next && (x.Interval.EndedAt == null || x.Interval.EndedAt > day))
            .Select(x => new ValueTuple<DateTimeOffset, DateTimeOffset?>(x.Interval.StartedAt, x.Interval.EndedAt)).ToArrayAsync(token);
        foreach (IGrouping<Guid?, StabilityMetric> instance in minutes.GroupBy(x => x.InstanceId))
        {
            StabilityMetric daily = new() { ServiceId = serviceId, InstanceId = instance.Key, Start = day, Daily = true };
            DateTimeOffset expected = day;
            foreach (StabilityMetric minute in instance)
            {
                daily.Incomplete |= minute.Start != expected;
                expected = minute.Start.AddMinutes(1);
                minute.Abnormal |= abnormalStarts.Contains(minute.Start) || health.Any(x => x.Start < minute.Start.AddMinutes(1) &&
                    (x.End == null || x.End > minute.Start));
                Add(daily, minute);
                if (!minute.Abnormal) db.StabilityMetrics.Remove(minute);
            }
            daily.Incomplete |= expected < next;
            db.StabilityMetrics.Add(daily);
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private static IQueryable<StabilityMetric> PendingMinutes(ServiceObservabilityDbContext db) =>
        db.StabilityMetrics.Where(minute => !minute.Daily && !db.StabilityMetrics.Any(day => day.Daily &&
            day.ServiceId == minute.ServiceId && day.InstanceId == minute.InstanceId &&
            day.Start <= minute.Start && minute.Start < day.Start.AddDays(1)));

    internal static void Add(StabilityMetric total, StabilityMetric row, bool mergeDistribution = true)
    {
        if (mergeDistribution && row.Requests > 0)
            total.Distribution = MetricDistribution.Merge(total.Distribution,
                row.Distribution is null ? null : JsonSerializer.Deserialize<MetricDistribution>(row.Distribution), total.Requests);
        total.HasHttpData |= row.HasHttpData || row.Requests > 0;
        total.Requests = checked(total.Requests + row.Requests);
        total.Errors = checked(total.Errors + row.Errors);
        total.RequestsWithStatus = checked(total.RequestsWithStatus + row.RequestsWithStatus);
        total.Seconds += row.Seconds;
        total.Incomplete |= row.Incomplete;
        total.Abnormal |= row.Abnormal;
        if (row.PeakCpu is double cpu) total.PeakCpu = Math.Max(total.PeakCpu ?? cpu, cpu);
        if (row.PeakMemory is double memory) total.PeakMemory = Math.Max(total.PeakMemory ?? memory, memory);
    }

    private static async Task DeleteInBatchesAsync<T>(DbSet<T> table, IQueryable<T> candidates, CancellationToken token)
        where T : class
    {
        IQueryable<long> ids = candidates.Select(x => EF.Property<long>(x, "RowId")).Order().Take(500);
        while (await table.Where(x => ids.Contains(EF.Property<long>(x, "RowId"))).ExecuteDeleteAsync(token) == 500) { }
    }
}
