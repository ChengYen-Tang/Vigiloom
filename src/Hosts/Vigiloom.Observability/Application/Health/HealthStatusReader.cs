using Microsoft.EntityFrameworkCore;
using System.Text.Json;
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
        IReadOnlyDictionary<Guid, ServiceHealthState>? InstanceStates = null)
    {
        internal Dictionary<Guid, (DateTimeOffset At, DependencyCheck[] Checks)>? Dependencies { get; init; }
    }

    /// <summary>Uses the same evidence and freshness rules for a bounded page of services.</summary>
    public async Task<IReadOnlyDictionary<Guid, OverviewStatus>> ReadManyAsync(IReadOnlyList<Guid> serviceIds,
        CancellationToken token, bool includeDependencies = false)
    {
        if (serviceIds.Count > 250 || serviceIds.Any(id => id.Version != 7) || serviceIds.Distinct().Count() != serviceIds.Count)
            throw new ArgumentException("Invalid services.", nameof(serviceIds));
        if (serviceIds.Count == 0) return new Dictionary<Guid, OverviewStatus>();
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = serviceIds.ToArray();
        HealthService[] existing = await (from service in db.Services.AsNoTracking()
                                         join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                                         where ids.Contains(service.Id)
                                         select new HealthService(service.Id, source.IsSelf, service.RevokedAt != null,
                                             source.RevokedAt != null, db.HealthTargets.Any(target => target.ServiceId == service.Id))).ToArrayAsync(token);
        Guid[] selfIds = existing.Where(x => x.IsSelf).Select(x => x.Id).ToArray();
        ActiveInstance[] activeInstances = selfIds.Length == 0 ? [] : await db.Instances.AsNoTracking()
            .Where(x => selfIds.Contains(x.ServiceId) && x.RetiredAt == null)
            .Select(x => new ActiveInstance(x.ServiceId, x.Id)).ToArrayAsync(token);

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
                              policy == null ? null : policy.Version, schedule == null ? null : new ScheduleEvidence(
                                  schedule.Enabled, schedule.LastEvaluatedAt, schedule.EvidenceAt, schedule.SourceVersion,
                                  schedule.ServiceVersion, schedule.TargetVersion, schedule.InstanceVersion, schedule.NetworkVersion,
                                  schedule.State, schedule.Streak, schedule.StreakCount, schedule.StreakAt,
                                  includeDependencies ? schedule.DependenciesJson : null))).ToArrayAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        ILookup<Guid, HealthRow> lookup = rows.ToLookup(row => row.ServiceId);
        ILookup<Guid, Guid> instancesByService = activeInstances.ToLookup(instance => instance.ServiceId, instance => instance.Id);
        return existing.ToDictionary(x => x.Id, x => Evaluate(lookup[x.Id].ToArray(), x.Configured, now,
            x.CollectionStopped, x.SourceRevoked, x.IsSelf, instancesByService[x.Id]));
    }

    private static OverviewStatus Evaluate(HealthRow[] rows, bool configured, DateTimeOffset now, bool collectionStopped, bool sourceRevoked, bool isSelf, IEnumerable<Guid> activeInstances)
    {
        EvaluatedHealth[] states = new EvaluatedHealth[rows.Length];
        Dictionary<Guid, (DateTimeOffset, DependencyCheck[])>? dependencies = null;
        ServiceHealthUnknownReason reasons = ServiceHealthUnknownReason.None;
        if (rows.Length == 0)
            reasons = configured ? ServiceHealthUnknownReason.Disabled : ServiceHealthUnknownReason.NotConfigured;
        for (int i = 0; i < rows.Length; i++)
        {
            HealthRow row = rows[i];
            ScheduleEvidence? schedule = row.Schedule;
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
            if (isSelf && row.InstanceId is Guid instance && states[i] != EvaluatedHealth.Unknown &&
                schedule.LastEvaluatedAt is DateTimeOffset checkedAt && schedule.DependenciesJson is string json)
            {
                dependencies ??= [];
                dependencies[instance] = (checkedAt, JsonSerializer.Deserialize<DependencyCheck[]>(json) ?? []);
            }
            if (expired.State.State == EvaluatedHealth.Unknown)
            {
                TimeSpan freshness = TimeSpan.FromSeconds(2 * row.IntervalSeconds + row.TimeoutSeconds);
                reasons |= expired.ExpiredAt is not null || schedule.LastEvaluatedAt is { } last && last + freshness <= now
                    ? ServiceHealthUnknownReason.Expired : ServiceHealthUnknownReason.Waiting;
                if (isSelf && (expired.ExpiredAt is not null || schedule.LastEvaluatedAt is { } observed && observed + freshness <= now))
                    states[i] = EvaluatedHealth.Unhealthy;
            }
        }
        Dictionary<Guid, ServiceHealthState>? instanceStates = null;
        if (isSelf)
        {
            ILookup<Guid?, EvaluatedHealth> byInstance = rows.Select((row, index) => (row.InstanceId, State: states[index]))
                .ToLookup(row => row.InstanceId, row => row.State);
            instanceStates = activeInstances.ToDictionary(id => id, id => (ServiceHealthState)HealthAggregation.Combine(byInstance[id]).State);
        }
        HealthAggregate aggregate = isSelf ? HealthAggregation.Combine(instanceStates!.Values.Select(x => (EvaluatedHealth)x)) : HealthAggregation.Combine(states);
        return new(new((ServiceHealthState)aggregate.State, aggregate.Participants, aggregate.Unknown, reasons),
            rows.Max(x => x.Schedule?.LastEvaluatedAt), collectionStopped, sourceRevoked, instanceStates)
            { Dependencies = dependencies };
    }

    private sealed record HealthService(Guid Id, bool IsSelf, bool CollectionStopped, bool SourceRevoked, bool Configured);
    private readonly record struct ActiveInstance(Guid ServiceId, Guid Id);
    private sealed record HealthRow(Guid ServiceId, int IntervalSeconds, int TimeoutSeconds, byte[] TargetVersion, HealthCollectionMode Mode,
        byte[] ServiceVersion, DateTimeOffset? ServiceRevoked, byte[] SourceVersion, DateTimeOffset? SourceRevoked,
        Guid? InstanceId, byte[]? InstanceVersion, DateTimeOffset? InstanceRetired, byte[]? PolicyVersion, ScheduleEvidence? Schedule);
    private sealed record ScheduleEvidence(bool Enabled, DateTimeOffset? LastEvaluatedAt, DateTimeOffset? EvidenceAt, byte[]? SourceVersion,
        byte[]? ServiceVersion, byte[]? TargetVersion, byte[]? InstanceVersion, byte[]? NetworkVersion,
        byte State, byte Streak, int StreakCount, DateTimeOffset? StreakAt, string? DependenciesJson);

    private static bool Same(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}
