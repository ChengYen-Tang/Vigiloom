using Microsoft.EntityFrameworkCore;
using System.Runtime.ExceptionServices;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Builds bounded service history from retained, explicitly configured health intervals.</summary>
public sealed class HealthHistoryReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int MaximumIntervals = 20000;

    public async Task<MonitoringChange[]> ReadChangesAsync(MonitoringChangeQuery query, CancellationToken token) =>
        (await ReadSummaryAsync(query, token, includeStability: false)).Changes;

    public async Task<ServiceSummary> ReadSummaryAsync(MonitoringChangeQuery query, CancellationToken token, bool includeStability = true)
    {
        // Include the state immediately before the window. Clipping an existing outage is not a transition.
        DateTimeOffset start = query.From.ToUniversalTime().AddTicks(-1);
        DateTimeOffset end = query.Until.ToUniversalTime();
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        Dictionary<Guid, HealthTimelineResult> timelines = await ReadTimelinesAsync(db, query.Ids, start, end, token);
        MonitoringChange[] changes = timelines.SelectMany(pair => Changes(pair.Key, pair.Value.Segments))
            .OrderByDescending(x => x.At).ThenBy(x => x.Id).Take(3).ToArray();
        return new(changes, includeStability ? timelines.Select(pair =>
            Summarize(pair.Key, pair.Value.Segments, query.From, end)).ToArray() : null);
    }

    internal static ServiceStability Summarize(Guid id, IReadOnlyList<HealthTimelineSegment> segments, DateTimeOffset from, DateTimeOffset until)
    {
        int count = until - from <= TimeSpan.FromHours(1) ? 30 : 24;
        ServiceHealthState[] cells = new ServiceHealthState[count];
        long[] known = new long[count];
        long ticks = (until - from).Ticks;
        long affected = 0;
        foreach (HealthTimelineSegment segment in segments)
        {
            if (segment.State == EvaluatedHealth.Unknown) continue;
            long start = Math.Max(0, (segment.Start - from).Ticks);
            long end = Math.Min(ticks, (segment.End - from).Ticks);
            if (end <= start) continue;
            if (segment.State is EvaluatedHealth.Degraded or EvaluatedHealth.Unhealthy) affected += end - start;
            for (int i = (int)(start * count / ticks); i < count && i * ticks / count < end; i++)
            {
                long overlap = Math.Min(end, (i + 1) * ticks / count) - Math.Max(start, i * ticks / count);
                if (overlap <= 0) continue;
                known[i] += overlap;
                if ((int)segment.State > (int)cells[i]) cells[i] = (ServiceHealthState)segment.State;
            }
        }
        // A partially observed interval may show an incident, but cannot certify a healthy cell.
        for (int i = 0; i < count; i++)
            if (cells[i] == ServiceHealthState.Healthy && known[i] < (i + 1) * ticks / count - i * ticks / count)
                cells[i] = ServiceHealthState.Unknown;
        return new(id, cells, TimeSpan.FromTicks(affected), TimeSpan.FromTicks(known.Sum()));
    }

    internal static IEnumerable<MonitoringChange> Changes(Guid id, IReadOnlyList<HealthTimelineSegment> segments)
    {
        for (int i = 1; i < segments.Count; i++)
        {
            EvaluatedHealth previous = segments[i - 1].State;
            HealthTimelineSegment current = segments[i];
            if (previous == current.State) continue;
            MonitoringChangeKind? kind = current.State switch
            {
                EvaluatedHealth.Degraded => MonitoringChangeKind.ServiceDegraded,
                EvaluatedHealth.Unhealthy => MonitoringChangeKind.ServiceUnhealthy,
                EvaluatedHealth.Healthy when previous is EvaluatedHealth.Degraded or EvaluatedHealth.Unhealthy => MonitoringChangeKind.ServiceRecovered,
                _ => null
            };
            if (kind.HasValue) yield return new(id, current.Start, kind.Value);
        }
    }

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
        Dictionary<Guid, HealthTimelineResult> timelines = await ReadTimelinesAsync(db, [serviceId], startAt, endAt, token);
        if (!timelines.TryGetValue(serviceId, out HealthTimelineResult? history)) throw new InvalidOperationException("Service no longer available.");
        return new(history.Segments.Select(x => new ServiceHealthInterval(x.Start, x.End, (ServiceHealthState)x.State, x.UnknownParticipants)).ToArray(),
            history.Availability, history.Coverage);
    }

    private static async Task<Dictionary<Guid, HealthTimelineResult>> ReadTimelinesAsync(ServiceObservabilityDbContext db,
        Guid[] serviceIds, DateTimeOffset startAt, DateTimeOffset endAt, CancellationToken token)
    {
        Dictionary<Guid, bool> services = await db.Services.AsNoTracking().Where(x => serviceIds.Contains(x.Id))
            .Select(x => new { x.Id, x.IsSelf }).ToDictionaryAsync(x => x.Id, x => x.IsSelf, token);
        if (services.Count == 0) return [];
        Guid[] self = services.Where(x => x.Value).Select(x => x.Key).ToArray();
        HistoryRow[] rows = await (from entry in HealthIntervalHistory.Read(db)
                          join schedule in db.HealthSchedules.AsNoTracking() on entry.Target.Id equals schedule.TargetId into schedules
                          from schedule in schedules.DefaultIfEmpty()
                          where serviceIds.Contains(entry.Target.ServiceId) && entry.Interval.StartedAt < endAt &&
                              (entry.Interval.EndedAt == null || entry.Interval.EndedAt > startAt)
                          orderby entry.Interval.StartedAt, entry.Interval.RowId
                          select new HistoryRow(entry.Target.ServiceId, entry.Interval, entry.State, entry.Target.IntervalSeconds,
                              entry.Target.TimeoutSeconds, entry.Target.Mode, schedule == null ? null :
                                  new Evidence(schedule.EvidenceAt, schedule.LastEvaluatedAt, schedule.NetworkVersion)))
            .Take(MaximumIntervals + 1).ToArrayAsync(token);
        if (rows.Length > MaximumIntervals) throw new HealthHistoryTooLargeException();
        HealthNetworkPolicy? policy = await db.HealthNetworkPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.Name == "central", token);
        Target[] targets = await db.HealthTargets.AsNoTracking().Where(x => serviceIds.Contains(x.ServiceId) && x.CreatedAt < endAt)
            .Select(x => new Target(x.ServiceId, x.Id, x.InstanceId, x.CreatedAt)).ToArrayAsync(token);
        Instance[] instances = self.Length == 0 ? [] : await db.Instances.AsNoTracking()
            .Where(x => self.Contains(x.ServiceId) && x.CreatedAt < endAt)
            .Select(x => new Instance(x.ServiceId, x.Id, x.CreatedAt, x.RetiredAt)).ToArrayAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        ILookup<Guid, HistoryRow> byService = rows.ToLookup(x => x.ServiceId);
        ILookup<Guid, Target> serviceTargets = targets.Where(x => x.InstanceId.HasValue || !services.GetValueOrDefault(x.ServiceId)).ToLookup(x => x.ServiceId);
        ILookup<Guid, Instance> serviceInstances = instances.ToLookup(x => x.ServiceId);
        Dictionary<Guid, HealthTimelineResult> result = new(services.Count);
        foreach ((Guid id, bool isSelf) in services)
        {
            token.ThrowIfCancellationRequested();
            result[id] = await BuildTimelineAsync(db, new(isSelf, byService[id], serviceTargets[id], serviceInstances[id]),
                policy, now, startAt, endAt, token);
        }
        return result;
    }

    private static async Task<HealthTimelineResult> BuildTimelineAsync(ServiceObservabilityDbContext db, Participants service,
        HealthNetworkPolicy? policy, DateTimeOffset now, DateTimeOffset startAt, DateTimeOffset endAt, CancellationToken token)
    {
        List<HealthTimelineInput> inputs = [];
        foreach (Instance instance in service.Instances)
        {
            DateTimeOffset? firstTarget = service.Targets.Where(x => x.InstanceId == instance.Id).Select(x => (DateTimeOffset?)x.CreatedAt).Min();
            DateTimeOffset missingEnd = firstTarget ?? instance.RetiredAt ?? endAt;
            if (instance.RetiredAt is { } retired && retired < missingEnd) missingEnd = retired;
            if (missingEnd > endAt) missingEnd = endAt;
            if (instance.CreatedAt < missingEnd) inputs.Add(new(instance.Id, EvaluatedHealth.Unknown, instance.CreatedAt, missingEnd));
        }
        Dictionary<Guid, List<(DateTimeOffset Start, DateTimeOffset End)>>? coverage = new();
        foreach (HistoryRow row in service.Rows)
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
                Evidence? schedule = row.Schedule;
                if (schedule is null || schedule.EvidenceAt is null || schedule.LastEvaluatedAt is null ||
                    schedule.EvidenceAt > now || schedule.LastEvaluatedAt > now || (row.Mode == HealthCollectionMode.Http && policy is null))
                    boundary = interval.StartedAt;
                else
                {
                    DateTimeOffset expiry = schedule.EvidenceAt.Value.AddSeconds(2 * row.IntervalSeconds + row.TimeoutSeconds);
                    if (expiry < boundary) { boundary = expiry; if (service.IsSelf) tailState = EvaluatedHealth.Unhealthy; }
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
        foreach (Target target in service.Targets)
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
        return HealthTimeline.Aggregate(startAt, endAt, inputs);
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

    private sealed record Participants(bool IsSelf, IEnumerable<HistoryRow> Rows, IEnumerable<Target> Targets, IEnumerable<Instance> Instances);
    private sealed record Target(Guid ServiceId, Guid Id, Guid? InstanceId, DateTimeOffset CreatedAt);
    private sealed record Instance(Guid ServiceId, Guid Id, DateTimeOffset CreatedAt, DateTimeOffset? RetiredAt);
    private sealed record Evidence(DateTimeOffset? EvidenceAt, DateTimeOffset? LastEvaluatedAt, byte[]? NetworkVersion);
    private sealed record HistoryRow(Guid ServiceId, HealthStateInterval Interval, EvaluatedHealth State, int IntervalSeconds,
        int TimeoutSeconds, HealthCollectionMode Mode, Evidence? Schedule);
}

/// <summary>The requested history exceeds the bounded query size and should be queried in shorter windows.</summary>
public sealed class HealthHistoryTooLargeException() : Exception("The health history window contains too many intervals.");

/// <summary>Concurrent changes prevented a consistent history read; the caller may retry.</summary>
public sealed class HealthHistoryBusyException() : Exception("Health history changed while it was being read.");

/// <summary>The requested service identifier or UTC history window is invalid.</summary>
public sealed class HealthHistoryRequestException(string message) : ArgumentException(message);
