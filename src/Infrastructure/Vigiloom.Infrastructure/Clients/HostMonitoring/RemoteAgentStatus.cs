using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public sealed class RemoteAgentStatus(HttpClient client) : IAgentStatusReader, IAgentOverviewReader, IAgentSettingsStatusReader, IAgentQueueCapacityStatusReader, IHostLogMonitoring, IVirtualMachineReader, IWatchdogReader
{
    public async Task<WatchdogView?> ReadAsync(Guid deviceId, int page, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/watchdog?page={page}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WatchdogView>(cancellationToken: token);
    }

    public async Task<VmOverview?> ReadAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/virtual-machines", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<VmOverview>(cancellationToken: token);
    }

    public async Task<AgentConnectionStatus[]> RecentAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<AgentConnectionStatus[]>("internal/v1/agent-connections/recent", token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty recent Agent response.");

    public async Task<AgentConnectionStatus?> GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/agent-status", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentConnectionStatus>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty Agent status.");
    }

    async Task<AgentSettingsStatus?> IAgentSettingsStatusReader.GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/agent-settings-status", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentSettingsStatus>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty Agent settings status.");
    }

    async Task<AgentQueueCapacityStatus?> IAgentQueueCapacityStatusReader.GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/agent-queue-capacity-status", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentQueueCapacityStatus>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty Agent queue capacity status.");
    }

    async Task<HostLogStatusView?> IHostLogMonitoring.GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/devices/{deviceId:D}/agent-log-status", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<HostLogStatusView>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty Agent log status.");
    }

    public async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<Guid> deviceIds, CancellationToken token)
    {
        if (deviceIds.Count == 0) return new Dictionary<Guid, AgentConnectionStatus>();
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/agent-connections", deviceIds, token);
        return await ReadConnectionsAsync(response, token);
    }

    public async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<DeviceAgentOverview> devices, CancellationToken token)
    {
        if (devices.Count == 0) return new Dictionary<Guid, AgentConnectionStatus>();
        using (HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/agent-connections/snapshot", devices, token))
        {
            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
                return await ReadConnectionsAsync(response, token);
        }
        return await GetConnectionsAsync(devices.Select(item => item.Device.DeviceId).ToArray(), token);
    }

    private static async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> ReadConnectionsAsync(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Dictionary<Guid, AgentConnectionStatus>>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty Agent overview.");
    }
}
