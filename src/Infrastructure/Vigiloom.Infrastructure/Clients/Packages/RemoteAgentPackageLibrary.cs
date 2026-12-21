using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.Packages;

public sealed class RemoteAgentPackageLibrary(HttpClient client) : IAgentPackageLibrary
{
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
