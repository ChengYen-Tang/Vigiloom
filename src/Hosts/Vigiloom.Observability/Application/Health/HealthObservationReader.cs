using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Reads one bounded page of raw observations, without inferring current health.</summary>
public sealed class HealthObservationReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    public async Task<IReadOnlyList<HealthCheckObservation>> LatestAsync(Guid serviceId, int page, CancellationToken token)
        => (await PageAsync(serviceId, page, token)).Items;

    public async Task<HealthObservationPage> HistoryAsync(Guid serviceId, DateTimeOffset start, DateTimeOffset end, int page, CancellationToken token)
    {
        if (serviceId.Version != 7 || page is < 1 or > int.MaxValue / 50 || start >= end || end - start > TimeSpan.FromDays(7))
            throw new ArgumentException("Invalid service, check window or page.");

        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<HealthCheckObservation> query =
            from observation in db.HealthObservations.AsNoTracking()
            join target in db.HealthTargets on observation.TargetId equals target.Id
            join instance in db.Instances on target.InstanceId equals instance.Id into matches
            from instance in matches.DefaultIfEmpty()
            where target.ServiceId == serviceId && observation.ObservedAt >= start && observation.ObservedAt < end
            orderby observation.ObservedAt descending, observation.RowId descending
            select new HealthCheckObservation(observation.TargetId, (HealthCheckObservationKind)observation.Kind,
                observation.ObservedAt, observation.ReceivedAt) { InstanceName = instance == null ? null : instance.ExternalInstanceId };
        HealthCheckObservation[] rows = await query.Skip((page - 1) * 50).Take(51).ToArrayAsync(token);
        return new(rows.Length > 50 ? rows[..50] : rows, rows.Length > 50 && page < int.MaxValue / 50);
    }

    public async Task<HealthObservationPage> PageAsync(Guid serviceId, int page, CancellationToken token)
    {
        if (serviceId.Version != 7 || page is < 1 or > 1000) throw new ArgumentException("Invalid service or page.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = await db.HealthTargets.AsNoTracking().Where(x => x.ServiceId == serviceId)
            .OrderBy(x => x.RowId).Skip((page - 1) * 50).Take(51).Select(x => x.Id).ToArrayAsync(token);
        if (ids.Length == 0) return new([], false);
        Guid[] selected = ids.Take(50).ToArray();
        Domain.Health.HealthObservation[] rows = await db.HealthObservations.AsNoTracking().Where(x => selected.Contains(x.TargetId))
            .GroupBy(x => x.TargetId)
            .Select(group => group.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.RowId).First())
            .ToArrayAsync(token);
        return new(rows.Select(x => new HealthCheckObservation(x.TargetId, (HealthCheckObservationKind)x.Kind, x.ObservedAt, x.ReceivedAt)).ToArray(), ids.Length > 50 && page < 1000);
    }
}
