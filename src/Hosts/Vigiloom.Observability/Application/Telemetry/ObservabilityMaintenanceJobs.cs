using Vigiloom.Infrastructure.Scheduling.Jobs;
using System.Net.Http.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Persistence;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Observability.Application.Telemetry;

public sealed class ObservabilityRetentionJob(TelemetryRetentionCleanup cleanup,
    IDbContextFactory<ServiceObservabilityDbContext> contexts, IHttpClientFactory clients,
    ILogger<ObservabilityRetentionJob> logger) : IObservabilityRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    public async Task RunAsync(CancellationToken token)
    {
        await cleanup.RunAsync(token);
        await cleanup.RunMetricsAsync(token);
        await new StabilityMetricRetention(contexts).RunAsync(token);
        await cleanup.RunHealthAsync(token);
        await cleanup.RunHostLogsAsync(token);
        HttpClient client = clients.CreateClient("operations");
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/timeline/trace-cleanup", new ApplicationLogCleanupRequest(policy.TraceDays), token);
            response.EnsureSuccessStatusCode();
            int removed = await response.Content.ReadFromJsonAsync<int>(cancellationToken: token);
            await tx.CommitAsync(token);
            if (removed < 500) break;
        }
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/timeline/health-cleanup", new ApplicationLogCleanupRequest(policy.HealthDays), token);
            response.EnsureSuccessStatusCode();
            int removed = await response.Content.ReadFromJsonAsync<int>(cancellationToken: token);
            await tx.CommitAsync(token);
            if (removed < 500) break;
        }
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/application-logs/cleanup", new ApplicationLogCleanupRequest(policy.LogDays), token);
            response.EnsureSuccessStatusCode();
            ApplicationLogCleanupResult? result = await response.Content.ReadFromJsonAsync<ApplicationLogCleanupResult>(cancellationToken: token)
                ?? throw new InvalidOperationException("Operations returned an empty cleanup result.");
            await tx.CommitAsync(token);
            logger.LogInformation("Removed {Count} expired application logs", result.Logs);
            if (!result.HasMore) break;
        }

    }
}

public sealed class ObservabilityMetricRollupJob(MetricRollupCoordinator coordinator) : IObservabilityMetricRollupJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    public Task RunAsync(CancellationToken token) => coordinator.RunAsync(token);
}
