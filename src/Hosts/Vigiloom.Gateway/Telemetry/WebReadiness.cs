using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vigiloom.Gateway.Telemetry;

internal sealed class WebReadiness(IHttpClientFactory clients) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        using HttpClient client = clients.CreateClient("WebReadiness");
        using HttpResponseMessage response = await client.GetAsync("health/live", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded();
    }
}
