using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.Client.Services;

internal sealed class BrowserAgentVersionClient(HttpClient client) : IAgentVersionClient, IAgentFleetClient
{
    public async Task<FleetPage> ReadAsync(FleetQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("api/v1/agent-management/fleet", query, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<FleetPage>(cancellationToken: token) ?? throw new InvalidDataException();
    }

    public async Task<FleetOutcome[]> AssignAsync(FleetChange[] changes, CancellationToken token)
    {
        AntiforgeryToken csrf = await client.GetFromJsonAsync<AntiforgeryToken>("api/v1/session/antiforgery", token)
            ?? throw new HttpRequestException("Missing antiforgery token.");
        using HttpRequestMessage request = new(HttpMethod.Post, "api/v1/agent-management/fleet/assign") { Content = JsonContent.Create(changes) };
        request.Headers.Add("RequestVerificationToken", csrf.RequestToken);
        using HttpResponseMessage response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<FleetOutcome[]>(cancellationToken: token) ?? throw new InvalidDataException();
    }

    public async Task<AgentVersionAssignmentView?> GetAsync(Guid agentId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"api/v1/agents/{agentId:D}/version-assignment", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentVersionAssignmentView>(cancellationToken: token);
    }

    public async Task<AgentPackagePage> PackagesAsync(int page, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"api/v1/agent-packages?page={page}", token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentPackagePage>(cancellationToken: token) ?? throw new HttpRequestException("Empty package response.");
    }

    public async Task<VersionAssignmentResult> SetAsync(Guid agentId, AgentVersionAssignmentUpdate update, CancellationToken token)
    {
        AntiforgeryToken csrf = await client.GetFromJsonAsync<AntiforgeryToken>("api/v1/session/antiforgery", token) ?? throw new HttpRequestException("Missing antiforgery token.");
        using HttpRequestMessage request = new(HttpMethod.Put, $"api/v1/agents/{agentId:D}/version-assignment") { Content = JsonContent.Create(update) };
        request.Headers.Add("RequestVerificationToken", csrf.RequestToken);
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        if (response.StatusCode == HttpStatusCode.NotFound) return VersionAssignmentResult.NotFound;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest) return VersionAssignmentResult.Conflict;
        response.EnsureSuccessStatusCode();
        return VersionAssignmentResult.Saved;
    }

    private sealed record AntiforgeryToken(string RequestToken);
}
