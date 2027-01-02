using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Mcp.Tests;

internal sealed class MonitoringQueries
{
    private readonly Guid deviceId = Guid.CreateVersion7();
    private readonly Guid agentId = Guid.CreateVersion7();
    private readonly Guid applicationId = Guid.CreateVersion7();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public void Map(WebApplication upstream)
    {
        upstream.MapGet($"/internal/v1/devices/{deviceId}/inventory/runtime", (string source, string? sort, int page) =>
            Results.Ok(new RuntimePage([new RuntimeRow(source, 42)], page, now) { AppliedSort = sort, IsPartial = true }));
        upstream.MapGet($"/internal/v1/services/{applicationId}/health-observations", (DateTimeOffset? from, DateTimeOffset? to, int page) =>
            Results.Ok(new HealthObservationPage([], from == now.AddDays(-7) && to == now && page == 2)));
        upstream.MapGet($"/internal/v1/device-management/{deviceId}", () =>
            Results.Ok(new DeviceDetails(deviceId, "host", "192.0.2.1", [], true, true, false, now, now, "1")
            {
                Adapters = [new("a", "LAN", "abc", ["192.0.2.1"]), new("b", "WAN", null, [])]
            }));
        upstream.MapGet($"/internal/v1/devices/{deviceId}/host-metrics/performance", () => Results.Ok(new HostMetricValue[]
        {
            new(now, now, AgentMetricKind.NetworkReceivedBytesPerSecond, "system.network", "a", 0) { AgentId = agentId },
            new(now, now, AgentMetricKind.NetworkSentBytesPerSecond, "system.network", "c", 20) { AgentId = agentId },
            new(now, now, AgentMetricKind.CpuTotalPercent, "cpu", "core", 10) { AgentId = agentId }
        }));
    }

    public async Task VerifyAsync(McpClient reader, CancellationToken token)
    {
        Task<CallToolResult> Read(string tool, string action, object args) => reader.CallToolAsync(tool,
            new Dictionary<string, object?> { [action] = args }, cancellationToken: token).AsTask();

        CallToolResult processes = await Read("query_host_inventory", "list_host_runtime",
            new { deviceId, agentId, source = "HostProcesses", sort = "-cpu", page = 2 });
        JsonElement snapshot = processes.StructuredContent!.Value;
        Assert.AreEqual("-cpu", snapshot.GetProperty("appliedSort").GetString());
        Assert.IsTrue(snapshot.GetProperty("isPartial").GetBoolean());
        Assert.IsTrue((await Read("query_host_inventory", "list_host_runtime",
            new { deviceId, agentId, source = "HostListeners", sort = "-cpu" })).IsError);

        CallToolResult history = await Read("query_application_health", "list_health_observations",
            new { id = applicationId, from = now.AddDays(-7), to = now, page = 2 });
        Assert.IsTrue(history.StructuredContent!.Value.GetProperty("hasMore").GetBoolean());
        Assert.IsFalse((await Read("query_application_health", "list_health_observations", new { id = applicationId }))
            .StructuredContent!.Value.GetProperty("hasMore").GetBoolean());
        Assert.IsTrue((await Read("query_application_health", "list_health_observations", new { id = applicationId, to = now })).IsError);
        Assert.IsTrue((await Read("query_application_health", "list_health_observations",
            new { id = applicationId, from = now.AddDays(-8), to = now })).IsError);

        CallToolResult traffic = await Read("query_host_metrics", "list_host_network", new { deviceId });
        JsonElement adapters = traffic.StructuredContent!.Value.GetProperty("items");
        Assert.AreEqual(3, adapters.GetArrayLength());
        Assert.AreEqual("LAN", adapters[0].GetProperty("adapter").GetProperty("name").GetString());
        Assert.AreEqual(0d, adapters[0].GetProperty("readings")[0].GetProperty("value").GetDouble());
        Assert.AreEqual(0, adapters[1].GetProperty("readings").GetArrayLength());
        Assert.AreEqual("c", adapters[2].GetProperty("adapterId").GetString());
    }
}
