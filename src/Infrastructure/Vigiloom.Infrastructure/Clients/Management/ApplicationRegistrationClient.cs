using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Infrastructure.Clients.Management;

public sealed class ApplicationRegistrationClient(HttpClient client)
{
    public async Task<ApplicationStateChangeStatus> RelinkAsync(Guid id, string version, Guid source, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync($"internal/v1/application-services/{id:D}/state",
            new ApplicationStateChange(version, "relink", actor, source), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token);
    }

    public async Task<RegisterApplicationResult> RegisterAsync(RegisterApplicationRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/application-services", request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty registration result.");
    }
}
