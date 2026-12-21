using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Coordinates service publication writes with health evidence in the caller's transaction.</summary>
public static class HealthPublicationCoordinator
{
    public static async Task<MonitoredService?> LockServiceAsync(ServiceObservabilityDbContext db, Guid serviceId, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("A publication transaction is required.");
        return await db.Services.FromSql($"SELECT * FROM [service].[Services] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {serviceId}").SingleOrDefaultAsync(token);
    }

    /// <summary>Invalidates current health evidence at the database-time publication boundary.</summary>
    /// <remarks>Call <see cref="LockServiceAsync"/> first in the same transaction and retain the service lock.</remarks>
    public static Task InvalidateAsync(ServiceObservabilityDbContext db, Guid serviceId, DateTimeOffset at, CancellationToken token, IEnumerable<IHealthTransitionSink>? sinks = null)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("A publication transaction is required.");
        return HealthInvalidation.ServiceAsync(db, serviceId, at, token, sinks);
    }
}
