using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;

namespace Vigiloom.Web.AgentVersions;

internal sealed class YaraScanAccess(IServiceProvider services, IHttpClientFactory clients)
{
    public async Task<YaraScanJob?> CreateAsync(Guid deviceId, YaraScanRequest request, Guid actor, CancellationToken token)
    {
        InventoryOwner? owner = await services.GetRequiredService<IAgentOwnerResolver>().ResolveAsync(deviceId, token);
        if (owner is null) return null;
        YaraCreateCommand command = new(new RegisteredAgentIdentity(owner.AgentId, owner.DeviceId, owner.DeviceGeneration), request, actor);
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync("internal/v1/yara-scans/create", command, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security service returned an empty scan.");
    }

    public async Task<IReadOnlyList<YaraScanJob>> ListAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/yara-scans/devices/{deviceId:D}", token);
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security service returned an empty list.");
    }

    public async Task<YaraScanJob?> GetAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/yara-scans/devices/{deviceId:D}/{scanId:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
    }

    public async Task<bool> CancelAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsync($"internal/v1/yara-scans/devices/{deviceId:D}/{scanId:D}/cancel", null, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        EnsureValid(response);
        return true;
    }

    private static void EnsureValid(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid scan request.");
        response.EnsureSuccessStatusCode();
    }
}
