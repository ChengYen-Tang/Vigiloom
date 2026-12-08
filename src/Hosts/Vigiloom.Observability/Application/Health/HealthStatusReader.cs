using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Domain.Health;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Calculates current service health from approved target evidence.</summary>
public sealed class HealthStatusReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    public async Task<ServiceHealthStatus?> ReadAsync(Guid serviceId, CancellationToken token)
    {
        IReadOnlyDictionary<Guid, OverviewStatus> statuses = await ReadManyAsync([serviceId], token);
        return statuses.GetValueOrDefault(serviceId)?.Status;
    }

    public sealed record OverviewStatus(ServiceHealthStatus Status, DateTimeOffset? LastEvaluatedAt, bool CollectionStopped, bool SourceRevoked,
        IReadOnlyDictionary<Guid, ServiceHealthState>? InstanceStates = null);

    /// <summary>Uses the same evidence and freshness rules for a bounded page of services.</summary>
    public async Task<IReadOnlyDictionary<Guid, OverviewStatus>> ReadManyAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token)
    {
        if (serviceIds.Count > 250 || serviceIds.Any(id => id.Version != 7) || serviceIds.Distinct().Count() != serviceIds.Count)
            throw new ArgumentException("Invalid services.", nameof(serviceIds));
        if (serviceIds.Count == 0) return new Dictionary<Guid, OverviewStatus>();
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = serviceIds.ToArray();
        var existing = await (from service in db.Services.AsNoTracking()
                              join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                              where ids.Contains(service.Id)
                              select new { service.Id, source.IsSelf, CollectionStopped = service.RevokedAt != null, SourceRevoked = source.RevokedAt != null }).ToArrayAsync(token);
        Guid[] selfIds = existing.Where(x => x.IsSelf).Select(x => x.Id).ToArray();
        var activeInstances = await db.Instances.AsNoTracking().Where(x => selfIds.Contains(x.ServiceId) && x.RetiredAt == null)
            .Select(x => new { x.ServiceId, x.Id }).ToArrayAsync(token);
        Guid[] configured = await db.HealthTargets.AsNoTracking().Where(x => ids.Contains(x.ServiceId))
            .Select(x => x.ServiceId).Distinct().ToArrayAsync(token);

        // Targets have a per-service limit. A single query captures all versions together so
        // a new authorization or network policy cannot reuse evidence from an old one.
        HealthRow[] rows = await (from target in db.HealthTargets.AsNoTracking()
                          join service in db.Services.AsNoTracking() on target.ServiceId equals service.Id
                          join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                          join schedule in db.HealthSchedules.AsNoTracking() on target.Id equals schedule.TargetId into schedules
                          from schedule in schedules.DefaultIfEmpty()
                          join instance in db.Instances.AsNoTracking() on target.InstanceId equals (Guid?)instance.Id into instances
                          from instance in instances.DefaultIfEmpty()
                          from policy in db.HealthNetworkPolicies.AsNoTracking().Where(x => x.Name == "central").DefaultIfEmpty()
                          where ids.Contains(target.ServiceId) && target.Enabled &&
                              (!source.IsSelf || (target.InstanceId != null && instance != null && instance.RetiredAt == null))
                          select new HealthRow(target.ServiceId, target.IntervalSeconds, target.TimeoutSeconds, target.Version, target.Mode,
                              service.Version, service.RevokedAt, source.Version, source.RevokedAt,
                              target.InstanceId, instance == null ? null : instance.Version,
                              instance == null ? null : instance.RetiredAt,
                              policy == null ? null : policy.Version, schedule)).ToArrayAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        ILookup<Guid, HealthRow> lookup = rows.ToLookup(row => row.ServiceId);
        HashSet<Guid> configuredSet = configured.ToHashSet();
        return existing.ToDictionary(x => x.Id, x => Evaluate(lookup[x.Id].ToArray(), configuredSet.Contains(x.Id), now,
            x.CollectionStopped, x.SourceRevoked, x.IsSelf, activeInstances.Where(i => i.ServiceId == x.Id).Select(i => i.Id).ToArray()));
    }

    private static OverviewStatus Evaluate(HealthRow[] rows, bool configured, DateTimeOffset now, bool collectionStopped, bool sourceRevoked, bool isSelf, Guid[] activeInstances)
    {
        EvaluatedHealth[]? states = new EvaluatedHealth[rows.Length];
        ServiceHealthUnknownReason reasons = ServiceHealthUnknownReason.None;
        if (rows.Length == 0)
            reasons = configured ? ServiceHealthUnknownReason.Disabled : ServiceHealthUnknownReason.NotConfigured;
        for (int i = 0; i < rows.Length; i++)
        {
            HealthRow? row = rows[i];
            HealthSchedule? schedule = row.Schedule;
            if (schedule is null || !schedule.Enabled || row.ServiceRevoked is not null || row.SourceRevoked is not null ||
                schedule.LastEvaluatedAt > now || schedule.EvidenceAt > now ||
                (row.InstanceId is not null && (row.InstanceVersion is null || row.InstanceRetired is not null)) ||
                !Same(schedule.SourceVersion, row.SourceVersion) || !Same(schedule.ServiceVersion, row.ServiceVersion) ||
                !Same(schedule.TargetVersion, row.TargetVersion) || !Same(schedule.InstanceVersion, row.InstanceVersion) ||
                (row.Mode == HealthCollectionMode.Http && (row.PolicyVersion is null || !Same(schedule.NetworkVersion, row.PolicyVersion))))
            {
                reasons |= schedule is null ? ServiceHealthUnknownReason.Waiting : ServiceHealthUnknownReason.Invalidated;
                continue;
            }
            HealthEvaluationState state = new((EvaluatedHealth)schedule.State, schedule.EvidenceAt,
                (HealthStreak)schedule.Streak, schedule.StreakCount, schedule.StreakAt, schedule.LastEvaluatedAt);
            HealthExpiryResult expired = HealthEvaluation.Expire(state, now, row.IntervalSeconds, row.TimeoutSeconds);
            states[i] = expired.State.State;
            if (expired.State.State == EvaluatedHealth.Unknown)
            {
                TimeSpan freshness = TimeSpan.FromSeconds(2 * row.IntervalSeconds + row.TimeoutSeconds);
                reasons |= expired.ExpiredAt is not null || schedule.LastEvaluatedAt is { } last && last + freshness <= now
                    ? ServiceHealthUnknownReason.Expired : ServiceHealthUnknownReason.Waiting;
                if (isSelf && (expired.ExpiredAt is not null || schedule.LastEvaluatedAt is { } observed && observed + freshness <= now))
                    states[i] = EvaluatedHealth.Unhealthy;
            }
        }
        Dictionary<Guid, ServiceHealthState>? instanceStates = isSelf ? activeInstances.ToDictionary(id => id, id => (ServiceHealthState)HealthAggregation.Combine(
            rows.Select((row, index) => (row, index)).Where(x => x.row.InstanceId == id).Select(x => states[x.index])).State) : null;
        HealthAggregate aggregate = isSelf ? HealthAggregation.Combine(instanceStates!.Values.Select(x => (EvaluatedHealth)x)) : HealthAggregation.Combine(states);
        return new(new((ServiceHealthState)aggregate.State, aggregate.Participants, aggregate.Unknown, reasons),
            rows.Max(x => x.Schedule?.LastEvaluatedAt), collectionStopped, sourceRevoked, instanceStates);
    }

    private sealed record HealthRow(Guid ServiceId, int IntervalSeconds, int TimeoutSeconds, byte[] TargetVersion, HealthCollectionMode Mode,
        byte[] ServiceVersion, DateTimeOffset? ServiceRevoked, byte[] SourceVersion, DateTimeOffset? SourceRevoked,
        Guid? InstanceId, byte[]? InstanceVersion, DateTimeOffset? InstanceRetired, byte[]? PolicyVersion, HealthSchedule? Schedule);

    private static bool Same(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}
