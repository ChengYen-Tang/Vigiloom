using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vigiloom.Mcp;

internal sealed class IdentityReadiness(IHttpClientFactory clients) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        using HttpClient client = clients.CreateClient(TokenAuthentication.SchemeName);
        using HttpResponseMessage response = await client.GetAsync("health/ready", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }
}
