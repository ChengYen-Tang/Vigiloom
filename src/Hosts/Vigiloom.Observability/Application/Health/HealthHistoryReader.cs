using Microsoft.EntityFrameworkCore;
using System.Runtime.ExceptionServices;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Builds bounded service history from retained, explicitly configured health intervals.</summary>
public sealed class HealthHistoryReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int MaximumIntervals = 20000;

    public async Task<ServiceHealthHistory?> ReadAsync(Guid serviceId, DateTimeOffset startAt, DateTimeOffset endAt, CancellationToken token)
    {
        if (serviceId.Version != 7 || startAt.Offset != TimeSpan.Zero || endAt.Offset != TimeSpan.Zero || startAt >= endAt || endAt - startAt > TimeSpan.FromDays(366))
            throw new HealthHistoryRequestException("Invalid health history request.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        if (endAt > now) throw new HealthHistoryRequestException("Health history cannot include the future.");
        if (!await db.Services.AsNoTracking().AnyAsync(x => x.Id == serviceId, token)) return null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            VersionSnapshot? before = await VersionsAsync(db, serviceId, token);
            ServiceHealthHistory? result = null;
            ExceptionDispatchInfo? failure = null;
            try { result = await ReadSnapshotAsync(db, serviceId, startAt, endAt, token); }
            catch (Exception ex) when (ex is InvalidOperationException or HealthHistoryTooLargeException or ArgumentException)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            VersionSnapshot? after = await VersionsAsync(db, serviceId, token);
            if (!SameVersions(before, after)) continue;
            failure?.Throw();
            return result;
        }
        throw new HealthHistoryBusyException();
    }

    private static async Task<ServiceHealthHistory> ReadSnapshotAsync(ServiceObservabilityDbContext db, Guid serviceId,
        DateTimeOffset startAt, DateTimeOffset endAt, CancellationToken token)
    {
        bool isSelf = await (from service in db.Services.AsNoTracking()
                            join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                            where service.Id == serviceId select source.IsSelf).SingleAsync(token);
        HistoryRow[] rows = await (from entry in HealthIntervalHistory.Read(db)
                          join schedule in db.HealthSchedules.AsNoTracking() on entry.Target.Id equals schedule.TargetId into schedules
                          from schedule in schedules.DefaultIfEmpty()
                          where entry.Target.ServiceId == serviceId && entry.Interval.StartedAt < endAt &&
                              (entry.Interval.EndedAt == null || entry.Interval.EndedAt > startAt)
                          orderby entry.Interval.StartedAt, entry.Interval.RowId
                          select new HistoryRow(entry.Interval, entry.State, entry.Target.IntervalSeconds, entry.Target.TimeoutSeconds, entry.Target.Mode, schedule))
            .Take(MaximumIntervals + 1).ToArrayAsync(token);
        if (rows.Length > MaximumIntervals) throw new HealthHistoryTooLargeException();
        HealthNetworkPolicy? policy = await db.HealthNetworkPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Name == "central", token);
        var targets = await db.HealthTargets.AsNoTracking().Where(x => x.ServiceId == serviceId && (!isSelf || x.InstanceId != null) && x.CreatedAt < endAt)
            .Select(x => new { x.Id, x.InstanceId, x.CreatedAt }).ToArrayAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        List<HealthTimelineInput> inputs = new(rows.Length + 8);
        if (isSelf)
        {
            var instances = await db.Instances.AsNoTracking().Where(x => x.ServiceId == serviceId && x.CreatedAt < endAt)
                .Select(x => new { x.Id, x.CreatedAt, x.RetiredAt }).ToArrayAsync(token);
            foreach (var instance in instances)
            {
                DateTimeOffset? firstTarget = targets.Where(x => x.InstanceId == instance.Id).Select(x => (DateTimeOffset?)x.CreatedAt).Min();
                DateTimeOffset missingEnd = firstTarget ?? instance.RetiredAt ?? endAt;
                if (instance.RetiredAt is { } retired && retired < missingEnd) missingEnd = retired;
                if (missingEnd > endAt) missingEnd = endAt;
                if (instance.CreatedAt < missingEnd) inputs.Add(new(instance.Id, EvaluatedHealth.Unknown, instance.CreatedAt, missingEnd));
            }
        }
        Dictionary<Guid, List<(DateTimeOffset Start, DateTimeOffset End)>>? coverage = new();
        foreach (HistoryRow? row in rows)
        {
            HealthStateInterval? interval = row.Interval;
            DateTimeOffset end = interval.EndedAt ?? endAt;
            if (interval.StartedAt >= end) continue;
            if (!coverage.TryGetValue(interval.TargetId, out List<(DateTimeOffset Start, DateTimeOffset End)>? spans)) coverage[interval.TargetId] = spans = [];
            spans.Add((interval.StartedAt, end));
            // State 4 is an explicit disabled period, not an Unknown participant.
            if (interval.State == 4) continue;
            EvaluatedHealth state = row.State;
            DateTimeOffset boundary = end;
            EvaluatedHealth tailState = EvaluatedHealth.Unknown;
            if (interval.EndedAt is null && interval.State != (byte)EvaluatedHealth.Unknown)
            {
                HealthSchedule? schedule = row.Schedule;
                if (schedule is null || schedule.EvidenceAt is null || schedule.LastEvaluatedAt is null ||
                    schedule.EvidenceAt > now || schedule.LastEvaluatedAt > now || (row.Mode == HealthCollectionMode.Http && policy is null))
                    boundary = interval.StartedAt;
                else
                {
                    DateTimeOffset expiry = schedule.EvidenceAt.Value.AddSeconds(2 * row.IntervalSeconds + row.TimeoutSeconds);
                    if (expiry < boundary) { boundary = expiry; if (isSelf) tailState = EvaluatedHealth.Unhealthy; }
                    if (row.Mode == HealthCollectionMode.Http && policy is not null && (schedule.NetworkVersion is null || !schedule.NetworkVersion.AsSpan().SequenceEqual(policy.Version)))
                    {
                        DateTimeOffset changed = await HealthStore.PolicyBoundaryAsync(db, interval.TargetId, policy.Id, policy.Generation,
                            schedule.LastEvaluatedAt.Value, token);
                        if (changed < boundary) { boundary = changed; tailState = EvaluatedHealth.Unknown; }
                    }
                    if (boundary < interval.StartedAt) boundary = interval.StartedAt;
                }
            }
            if (boundary > interval.StartedAt) inputs.Add(new(interval.TargetId, state, interval.StartedAt, boundary));
            if (boundary < end) inputs.Add(new(interval.TargetId, tailState, boundary, end));
        }
        foreach (var target in targets)
        {
            DateTimeOffset cursor = target.CreatedAt > startAt ? target.CreatedAt : startAt;
            if (coverage.TryGetValue(target.Id, out List<(DateTimeOffset Start, DateTimeOffset End)>? spans))
            {
                foreach ((DateTimeOffset Start, DateTimeOffset End) span in spans)
                {
                    DateTimeOffset gapEnd = span.Start < endAt ? span.Start : endAt;
                    if (cursor < gapEnd) inputs.Add(new(target.Id, EvaluatedHealth.Unknown, cursor, gapEnd));
                    if (span.End > cursor) cursor = span.End;
                }
            }
            if (cursor < endAt) inputs.Add(new(target.Id, EvaluatedHealth.Unknown, cursor, endAt));
        }
        HealthTimelineResult history = HealthTimeline.Aggregate(startAt, endAt, inputs);
        return new(history.Segments.Select(x => new ServiceHealthInterval(x.Start, x.End, (ServiceHealthState)x.State, x.UnknownParticipants)).ToArray(),
            history.Availability, history.Coverage);
    }

    private sealed record VersionEntry(Guid TargetId, byte[] TargetVersion, byte[]? ScheduleVersion);
    private sealed record VersionSnapshot(VersionEntry[] Entries, byte[]? PolicyVersion, byte[]? RetentionVersion);

    private static async Task<VersionSnapshot> VersionsAsync(ServiceObservabilityDbContext db, Guid serviceId, CancellationToken token)
    {
        VersionEntry[] targets = await (from target in db.HealthTargets.AsNoTracking()
                             join schedule in db.HealthSchedules.AsNoTracking() on target.Id equals schedule.TargetId into schedules
                             from schedule in schedules.DefaultIfEmpty()
                             where target.ServiceId == serviceId
                             orderby target.RowId
                             select new VersionEntry(target.Id, target.Version, schedule == null ? null : schedule.Version)).ToArrayAsync(token);
        byte[]? policy = await db.HealthNetworkPolicies.AsNoTracking().Where(x => x.Name == "central")
            .Select(x => x.Version).SingleOrDefaultAsync(token);
        byte[]? retention = await db.TelemetryRetentionSettings.AsNoTracking().Where(x => x.Slot == 1)
            .Select(x => x.Version).SingleOrDefaultAsync(token);
        return new(targets, policy, retention);
    }

    private static bool SameVersions(VersionSnapshot first, VersionSnapshot second)
    {
        if (!Same(first.PolicyVersion, second.PolicyVersion) || !Same(first.RetentionVersion, second.RetentionVersion) || first.Entries.Length != second.Entries.Length) return false;
        for (int i = 0; i < first.Entries.Length; i++)
        {
            VersionEntry? a = first.Entries[i]; VersionEntry? b = second.Entries[i];
            if (a.TargetId != b.TargetId || !Same(a.TargetVersion, b.TargetVersion) || !Same(a.ScheduleVersion, b.ScheduleVersion)) return false;
        }
        return true;
    }

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private sealed record HistoryRow(HealthStateInterval Interval, EvaluatedHealth State, int IntervalSeconds,
        int TimeoutSeconds, HealthCollectionMode Mode, HealthSchedule? Schedule);
}

/// <summary>The requested history exceeds the bounded query size and should be queried in shorter windows.</summary>
public sealed class HealthHistoryTooLargeException() : Exception("The health history window contains too many intervals.");

/// <summary>Concurrent changes prevented a consistent history read; the caller may retry.</summary>
public sealed class HealthHistoryBusyException() : Exception("Health history changed while it was being read.");

/// <summary>The requested service identifier or UTC history window is invalid.</summary>
public sealed class HealthHistoryRequestException(string message) : ArgumentException(message);
