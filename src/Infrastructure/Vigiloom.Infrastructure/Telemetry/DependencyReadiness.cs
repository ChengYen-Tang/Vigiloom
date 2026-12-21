using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client;
using StackExchange.Redis;
using Temporalio.Client;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Infrastructure.Telemetry;

public static class DependencyReadiness
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static void AddSchedulingReadiness(this IServiceCollection services, IConfiguration config)
    {
        // Operations falls back to its main database when Scheduling is not configured.
        if (config.GetConnectionString("Scheduling") is not { Length: > 0 } connection) return;
        services.AddHealthChecks().AddCheck("scheduling-database", new SchedulingDatabase(connection),
            HealthStatus.Degraded, timeout: Timeout);
    }

    private sealed class SchedulingDatabase(string connection) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            await using SqlConnection sql = new(connection);
            await sql.OpenAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }

    internal sealed class Broker(RabbitConnection connections) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            IConnection connection = await connections.GetAsync(cancellationToken);
            await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            return channel.IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded();
        }
    }

    internal sealed class Cache(IConnectionMultiplexer connection) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            await connection.GetDatabase().PingAsync().WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }

    internal sealed class Workflow(ITemporalClient client) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            bool serving = await client.Connection.CheckHealthAsync(options: new() { CancellationToken = cancellationToken });
            return serving ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded();
        }
    }
}
