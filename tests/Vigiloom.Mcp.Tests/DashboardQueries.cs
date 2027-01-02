using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Mcp.Tests;

internal sealed class DashboardQueries
{
    private readonly Guid groupId = Guid.CreateVersion7();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private readonly Guid[] hosts = [.. Enumerable.Range(0, 12).Select(_ => Guid.CreateVersion7())];
    private readonly Guid[] agents = [.. Enumerable.Range(0, 12).Select(_ => Guid.CreateVersion7())];
    private readonly Guid[] services = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];
    private int loadCalls;

    public void Map(WebApplication upstream)
    {
        DeviceOverviewItem[] devices = hosts.Select((id, i) => new DeviceOverviewItem(id, $"Host {i}", "192.0.2.1",
            [], true, true, [1], new(new(id, 1, true), new(agents[i], 1, now.AddDays(-2), null)))).ToArray();
        upstream.MapGet($"/internal/v1/device-management/overview/groups/{groupId}", () => Results.Ok(new DeviceOverviewPage(devices, 1, 250, false)));
        upstream.MapGet("/internal/v1/device-management/overview", (bool excludeSelf) => excludeSelf
            ? Results.Ok(new DeviceOverviewPage([], 1, 250, false)) : Results.BadRequest());
        upstream.MapGet("/internal/v1/group-management/services", (Guid? groupId, bool? excludeSelf) =>
            groupId == this.groupId ? Results.Ok(new GroupServiceOverviewPage(
                services.Select((id, i) => new GroupService(id, $"App {i}", "prod", true)).ToArray(), 1, 100, false))
                : excludeSelf == true ? Results.Ok(new GroupServiceOverviewPage([], 1, 100, false)) : Results.BadRequest());
        upstream.MapPost("/internal/v1/ping/overview-statuses", () => Results.Ok(new { }));
        upstream.MapPost("/internal/v1/agent-connections/snapshot", () => Results.Ok(new Dictionary<Guid, AgentConnectionStatus>
        {
            [hosts[0]] = new(hosts[0], AgentConnectionState.Online, now, 90)
            {
                Changes = new(now.AddHours(-2), null, now.AddMinutes(-10), null)
            }
        }));
        upstream.MapPost("/internal/v1/history/ping-changes", () => Results.Ok(new MonitoringChange[]
        {
            new(hosts[0], now.AddMinutes(-1), MonitoringChangeKind.PingRecovered)
        }));
        upstream.MapPost("/internal/v1/host-metrics/overview", (MonitoringChangeQuery query) =>
        {
            Interlocked.Increment(ref loadCalls);
            if (!query.Ids.ToHashSet().SetEquals(agents)) return Results.BadRequest();
            return Results.Ok(hosts.Select((id, i) => new HostLoad(id, i, now, 12 - i, now,
                i == 0 ? 0 : null, now, "/", 10)).Append(new(Guid.CreateVersion7(), 100, now, 100, now, 100, now, "/", 0)));
        });
        upstream.MapPost("/internal/v1/public-observation/statuses", () => Results.Ok(new { }));
        upstream.MapPost("/internal/v1/reception/latest-by-service", () => Results.Ok(new { }));
        upstream.MapPost("/internal/v1/health/overview", (MonitoringChangeQuery query) => Results.Ok(new ServiceSummary(
            [new(services[0], now.AddMinutes(-3), MonitoringChangeKind.ServiceRecovered)],
            query.Until - query.From == TimeSpan.FromHours(1) ?
            [
                new(services[0], [ServiceHealthState.Healthy], TimeSpan.Zero, TimeSpan.FromHours(1)),
                new(services[1], [ServiceHealthState.Degraded], TimeSpan.FromMinutes(3), TimeSpan.FromHours(1)),
                new(services[2], [ServiceHealthState.Unknown], TimeSpan.Zero, TimeSpan.Zero)
            ] : null)));
    }

    public async Task VerifyAsync(McpClient reader, CancellationToken token)
    {
        async Task<JsonElement> Workspace(int? hours = null, string? rankBy = null)
        {
            Dictionary<string, object?> input = new() { ["groupId"] = groupId };
            if (hours.HasValue) input["hours"] = hours;
            if (rankBy is not null) input["rankBy"] = rankBy;
            CallToolResult result = await reader.CallToolAsync("get_workspace", input, cancellationToken: token);
            Assert.AreNotEqual(true, result.IsError);
            return result.StructuredContent!.Value;
        }

        JsonElement basic = await Workspace();
        Assert.IsFalse(basic.TryGetProperty("insights", out _));
        Assert.AreEqual(0, loadCalls);
        JsonElement response = await Workspace(1);
        JsonElement insights = response.GetProperty("insights");
        Assert.AreEqual(12, insights.GetProperty("registeredHosts").GetInt32());
        Assert.AreEqual(10, insights.GetProperty("hosts").GetArrayLength());
        Assert.AreEqual("Host 11", insights.GetProperty("hosts")[0].GetProperty("name").GetString());
        Assert.AreEqual(2, insights.GetProperty("services").GetArrayLength());
        Assert.AreEqual("App 1", insights.GetProperty("services")[0].GetProperty("name").GetString());
        foreach (string signal in new[] { "ping", "agents", "services" })
            Assert.AreEqual(1, response.GetProperty(signal).GetProperty("recentChanges").GetArrayLength(), signal);
        JsonElement memory = await Workspace(24, "Memory");
        Assert.AreEqual(2, memory.GetProperty("agents").GetProperty("recentChanges").GetArrayLength());
        Assert.AreEqual("Host 0", memory.GetProperty("insights").GetProperty("hosts")[0].GetProperty("name").GetString());
        Assert.IsFalse(memory.GetProperty("insights").TryGetProperty("services", out JsonElement missing) && missing.ValueKind != JsonValueKind.Null);
        JsonElement disk = (await Workspace(1, "Disk")).GetProperty("insights").GetProperty("hosts");
        Assert.AreEqual(1, disk.GetArrayLength());
        Assert.AreEqual(0d, disk[0].GetProperty("disk").GetDouble());
        CallToolResult invalid = await reader.CallToolAsync("get_workspace", new Dictionary<string, object?> { ["hours"] = 2 }, cancellationToken: token);
        Assert.IsTrue(invalid.IsError);
        CallToolResult ordinary = await reader.CallToolAsync("get_workspace", new Dictionary<string, object?> { ["hours"] = 1 }, cancellationToken: token);
        JsonElement defaults = ordinary.StructuredContent!.Value;
        Assert.IsFalse(defaults.GetProperty("ping").GetProperty("unavailable").GetBoolean());
        Assert.IsFalse(defaults.GetProperty("services").GetProperty("unavailable").GetBoolean());
        Assert.AreEqual(0, defaults.GetProperty("insights").GetProperty("registeredHosts").GetInt32());
    }
}
