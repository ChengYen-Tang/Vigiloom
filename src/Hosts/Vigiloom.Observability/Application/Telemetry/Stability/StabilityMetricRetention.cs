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
        DateTimeOffset? first = await db.StabilityMetrics.Where(x => !x.Daily && x.Start < compactBefore && x.Start >= keepMetrics)
            .MinAsync(x => (DateTimeOffset?)x.Start, token);
        for (DateTimeOffset day = new(first.GetValueOrDefault(compactBefore).UtcDateTime.Date); day < compactBefore; day = day.AddDays(1))
        {
            Guid[] services = await db.StabilityMetrics.Where(x => !x.Daily && x.Start >= day && x.Start < day.AddDays(1))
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
        (DateTimeOffset Start, DateTimeOffset? End)[] health = await (
            from interval in db.HealthStateIntervals.AsNoTracking()
            join target in db.HealthTargets on interval.TargetId equals target.Id
            where target.ServiceId == serviceId && (interval.State == (byte)EvaluatedHealth.Degraded ||
                interval.State == (byte)EvaluatedHealth.Unhealthy) && interval.StartedAt < next && (interval.EndedAt == null || interval.EndedAt > day)
            select new ValueTuple<DateTimeOffset, DateTimeOffset?>(interval.StartedAt, interval.EndedAt)).ToArrayAsync(token);
        StabilityMetric[] minutes = await db.StabilityMetrics.Where(x => x.ServiceId == serviceId && !x.Daily &&
            x.Start >= day && x.Start < next).OrderBy(x => x.Start).ToArrayAsync(token);
        Guid?[] ids = await db.StabilityMetrics.Where(x => x.ServiceId == serviceId && x.Daily && x.Start == day)
            .Select(x => x.InstanceId).ToArrayAsync(token);
        HashSet<Guid?> completed = [.. ids];
        foreach (IGrouping<Guid?, StabilityMetric> instance in minutes.GroupBy(x => x.InstanceId))
        {
            if (completed.Contains(instance.Key)) continue;
            StabilityMetric daily = new() { ServiceId = serviceId, InstanceId = instance.Key, Start = day, Daily = true };
            DateTimeOffset expected = day;
            foreach (StabilityMetric minute in instance)
            {
                daily.Incomplete |= minute.Start != expected;
                expected = minute.Start.AddMinutes(1);
                minute.Abnormal |= health.Any(x => x.Start < minute.Start.AddMinutes(1) &&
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
