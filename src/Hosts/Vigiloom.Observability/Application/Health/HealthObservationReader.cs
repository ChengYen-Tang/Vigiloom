using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Reads one bounded page of the latest raw observations, without inferring current health.</summary>
public sealed class HealthObservationReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    public async Task<IReadOnlyList<HealthCheckObservation>> LatestAsync(Guid serviceId, int page, CancellationToken token)
        => (await PageAsync(serviceId, page, token)).Items;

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
