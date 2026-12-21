using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public sealed class RemoteInventoryStatus(HttpClient client)
{
    public async Task<InventorySettingsStatus?> GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/inventory-settings-status", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<InventorySettingsStatus>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned empty inventory status.");
    }
}
