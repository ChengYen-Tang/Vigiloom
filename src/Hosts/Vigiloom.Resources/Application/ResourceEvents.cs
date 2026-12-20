using System.Net;
using System.Text.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Resources.DeploymentLinks;

namespace Vigiloom.Resources.Application;

public sealed class ResourceEvents(InstanceDeploymentCleanup cleanup, NetworkInventory inventory, IHttpClientFactory clients)
    : IServiceEventHandler
{
    public async Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
    {
        if (message.Kind != nameof(AgentNetworkReported))
        {
            await cleanup.HandleAsync(message, cancellationToken);
            return;
        }
        AgentNetworkReported report = JsonSerializer.Deserialize<AgentNetworkReported>(message.Payload)
            ?? throw new InvalidOperationException("Missing network inventory identity.");
        using HttpClient client = clients.CreateClient("network-inventory");
        using HttpResponseMessage response = await client.GetAsync(
            $"internal/v1/devices/{report.DeviceId:D}/inventory/network?agentId={report.AgentId:D}&deviceGeneration={report.DeviceGeneration}",
            cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent) return;
        NetworkInventorySnapshot snapshot = await response.Content.ReadFromJsonAsync<NetworkInventorySnapshot>(cancellationToken)
            ?? throw new InvalidOperationException("Missing network inventory.");
        if (snapshot.Generation < report.Generation) throw new InvalidOperationException("Stale network inventory.");
        await inventory.ApplyAsync(report, snapshot, cancellationToken);
    }
}
