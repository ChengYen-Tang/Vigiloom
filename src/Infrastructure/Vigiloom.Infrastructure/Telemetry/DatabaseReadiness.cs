using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vigiloom.Infrastructure.Telemetry;

/// <summary>Checks whether a service can connect to its own database.</summary>
public sealed class DatabaseReadiness<TContext>(IDbContextFactory<TContext> contexts) : IHealthCheck where TContext : DbContext
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using TContext db = await contexts.CreateDbContextAsync(cancellationToken);
        bool connected = await db.Database.CanConnectAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return connected ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }
}
