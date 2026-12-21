using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Infrastructure.Clients.Platform;

public sealed class JobOverview(RemoteJobOverview remote)
{
    public Task<WorkOverview> GetAsync(CancellationToken token) => remote.GetAsync(token);
}

public sealed class RemoteJobOverview(HttpClient client)
{
    public async Task<bool> DatabaseHealthyAsync(CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync("health/ready", HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<WorkOverview> GetAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<WorkOverview>("internal/v1/diagnostics/jobs", token)
        ?? throw new InvalidOperationException("Operations service returned an empty job overview.");

    public async Task<SchedulerHeartbeatsInfo> SchedulerAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<SchedulerHeartbeatsInfo>("internal/v1/diagnostics/scheduler", token)
        ?? throw new InvalidOperationException("Operations service returned empty scheduler diagnostics.");

    public async Task<WorkerDiagnosticsInfo> WorkersAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<WorkerDiagnosticsInfo>("internal/v1/diagnostics/workers", token)
        ?? throw new InvalidOperationException("Operations service returned empty worker diagnostics.");
}
