using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.Activity;

public sealed class HostLogEvidenceReader(HttpClient client)
{
    public async Task<HostLogEvidenceView?> GetAsync(Guid deviceId, Guid agentId, Guid messageId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/host-logs/{deviceId:D}/{agentId:D}/{messageId:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<HostLogEvidenceView>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations returned an empty host log evidence response.");
    }
}
