using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.Packages;

public sealed class RemoteAgentPackageLibrary(HttpClient client) : IAgentPackageLibrary
{
    public Task<FleetPage> ReadAsync(FleetQuery query, CancellationToken token) =>
        SendAsync<FleetPage>("fleet", query, token);

    public Task<FleetOutcome[]> AssignAsync(FleetCommand command, CancellationToken token) =>
        SendAsync<FleetOutcome[]>("assign", command, token);

    private async Task<T> SendAsync<T>(string action, object request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync($"internal/v1/agent-packages/{action}", request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidDataException();
    }

    public async Task CopyDownloadAsync(string version, string runtimeIdentifier, Stream output, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using HttpRequestMessage request = new(HttpMethod.Post, "internal/v1/agent-packages/download-progress")
            { Content = JsonContent.Create(new { version, runtimeIdentifier }) };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using Stream input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await input.CopyToAsync(output, timeout.Token);
    }

    public async Task<bool> CacheAsync(string version, string runtimeIdentifier, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/agent-packages/download", new { version, runtimeIdentifier }, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (response.StatusCode == HttpStatusCode.Conflict) throw new InvalidOperationException("The package conflicts with an existing assignment.");
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<AgentPackageRemovalResult> RemoveAsync(Guid packageId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.DeleteAsync($"internal/v1/agent-packages/{packageId:D}/cache", token);
        response.EnsureSuccessStatusCode();
        AgentPackageRemovalResult result = await response.Content.ReadFromJsonAsync<AgentPackageRemovalResult>(cancellationToken: token);
        return Enum.IsDefined(result) ? result : AgentPackageRemovalResult.NotFound;
    }
}
