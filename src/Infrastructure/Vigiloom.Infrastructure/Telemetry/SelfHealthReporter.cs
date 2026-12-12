using System.Net.Http.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Telemetry;

/// <summary>Periodically reports this process's own readiness to the internal receiver.</summary>
internal sealed class SelfHealthReporter(IHttpClientFactory clients, HealthCheckService checks,
    SelfTelemetryIdentity identity, ILogger<SelfHealthReporter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                HealthReport result = await checks.CheckHealthAsync(stoppingToken);
                HealthCheckObservationKind state = result.Status switch
                {
                    HealthStatus.Healthy => HealthCheckObservationKind.Healthy,
                    HealthStatus.Degraded => HealthCheckObservationKind.Degraded,
                    _ => HealthCheckObservationKind.Unhealthy
                };
                SelfHealthReport report = new(identity.ServiceName, identity.Environment, identity.InstanceId,
                    Guid.CreateVersion7(), DateTimeOffset.UtcNow, state);
                using HttpClient client = clients.CreateClient("Vigiloom.SelfHealth");
                using HttpResponseMessage response = await client.PostAsJsonAsync(new Uri(identity.Receiver, "internal/v1/self-health"), report, stoppingToken);
                if (!response.IsSuccessStatusCode)
                    logger.LogDebug("Self health report was not accepted: {StatusCode}", response.StatusCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Could not report self health"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
