using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.Packages;

public sealed class RemoteAgentReleases(HttpClient client)
{
    public async Task<AgentReleasePage> GetAsync(int page, CancellationToken token) =>
        await client.GetFromJsonAsync<AgentReleasePage>($"internal/v1/agent-releases?page={page}", token)
        ?? throw new InvalidOperationException("Resources service returned an empty release list.");
}
