using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Mcp.Tests;

internal sealed class VirtualizationQueries
{
    private readonly Guid esxi = Guid.CreateVersion7();
    private readonly Guid hyperV = Guid.CreateVersion7();
    private readonly Guid kvm = Guid.CreateVersion7();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public void Map(WebApplication upstream)
    {
        foreach (Guid id in new[] { esxi, hyperV, kvm })
            upstream.MapGet($"/internal/v1/device-management/{id}", () =>
                Results.Ok(new DeviceDetails(id, "host", "192.0.2.2", [], id != esxi, true, false, now, now, "1") { IsEsxi = id == esxi }));
        VirtualMachine[] guests = Enumerable.Range(1, 51)
            .Select(i => new VirtualMachine(Guid.CreateVersion7(), $"Lab-{i:D2}", VmPower.Off))
            .Append(new(Guid.CreateVersion7(), "Lab-running", VmPower.Running)).ToArray();
        upstream.MapGet($"/internal/v1/devices/{hyperV}/virtual-machines", () => Results.Ok(new VmOverview(
            new(VmBatch.Version, Guid.CreateVersion7(), now, Hypervisor.HyperV, VmCollection.Complete, guests), false)));
        upstream.MapGet($"/internal/v1/devices/{kvm}/virtual-machines", () => Results.Ok(new VmOverview(
            new(VmBatch.Version, Guid.CreateVersion7(), now, Hypervisor.Kvm, VmCollection.PermissionDenied, []), true)));
        upstream.MapGet($"/internal/v1/esxi/{esxi}", (bool machines, bool logs, bool runtime) =>
            Results.Ok(new EsxiOverview(EsxiStatus.Partial, now, now,
                new("esxi", null, null, null, null, 4, null, null, [], [], [new("ds", EsxiStorage.Shared, 100, 0)], null, true),
                now.AddMinutes(-2), machines ? guests : null,
                logs ? new(EsxiStatus.Connected, [new("hostd", ["started", "stopped"])]) : null)
            {
                Runtime = runtime ? new(now, EsxiStatus.Connected, [new(1, "A", null, null), new(2, "B", null, 0)],
                    EsxiStatus.AccessDenied, []) : null
            }));
        upstream.MapGet($"/internal/v1/esxi/{esxi}/performance", () =>
            Results.Ok(new EsxiSample[] { new(now, 15, null, [new("vmnic0", 0, null), new("vmnic1", 1, 1)]) }));
    }

    public async Task VerifyAsync(McpClient reader, CancellationToken token)
    {
        Task<CallToolResult> Read(string action, object args) => reader.CallToolAsync("query_virtualization",
            new Dictionary<string, object?> { [action] = args }, cancellationToken: token).AsTask();
        async Task<JsonElement> Data(string action, object args)
        {
            CallToolResult result = await Read(action, args);
            Assert.AreNotEqual(true, result.IsError, action);
            return result.StructuredContent!.Value;
        }

        JsonElement host = await Data("list_virtual_machines", new { deviceId = hyperV, search = "lab", power = "Off", page = 2 });
        Assert.AreEqual("HyperV", host.GetProperty("provider").GetString());
        Assert.AreEqual(51, host.GetProperty("guests").GetProperty("total").GetInt32());
        Assert.AreEqual("Lab-51", host.GetProperty("guests").GetProperty("items")[0].GetProperty("name").GetString());
        JsonElement denied = await Data("list_virtual_machines", new { deviceId = kvm });
        Assert.AreEqual("PermissionDenied", denied.GetProperty("status").GetString());
        Assert.IsTrue((await Read("list_virtual_machines", new { deviceId = kvm, page = 0 })).IsError);
        Assert.IsFalse(denied.TryGetProperty("guests", out JsonElement missing) && missing.ValueKind != JsonValueKind.Null);
        JsonElement old = await Data("list_virtual_machines", new { deviceId = esxi });
        Assert.IsTrue(old.GetProperty("stale").GetBoolean());
        Assert.AreEqual(52, old.GetProperty("guests").GetProperty("total").GetInt32());
        JsonElement details = await Data("get_esxi_host", new { deviceId = esxi });
        Assert.AreEqual(0L, details.GetProperty("inventory").GetProperty("datastores").GetProperty("items")[0].GetProperty("freeBytes").GetInt64());
        JsonElement activity = await Data("get_esxi_runtime", new { deviceId = esxi });
        Assert.AreEqual("B", activity.GetProperty("processes").GetProperty("items")[0].GetProperty("name").GetString());
        JsonElement logs = await Data("list_esxi_logs", new { deviceId = esxi, source = "hostd", search = "STOP" });
        Assert.AreEqual(1, logs.GetProperty("lines").GetProperty("total").GetInt32());
        JsonElement metrics = await Data("list_esxi_performance", new { deviceId = esxi, from = now.AddHours(-1), until = now, adapterId = "vmnic0" });
        Assert.AreEqual(0d, metrics.GetProperty("items")[0].GetProperty("traffic").GetProperty("receivedBytesPerSecond").GetDouble());
        Assert.IsTrue((await Read("list_esxi_performance", new { deviceId = esxi, from = now.AddHours(-25), until = now })).IsError);
    }
}
