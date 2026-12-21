using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Clients.Network;

namespace Vigiloom.Mcp.Tools;

internal sealed class NetworkTools(IDeviceManagement devices,
    IPingStatusReader ping,
    RemotePingHistory history,
    RemoteSpeedHistory speed,
    ISpeedCancellation cancellation)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read current Ping results for every configured device target.")]
    public async Task<DevicePingStatus> GetPingStatus(Guid deviceId, CancellationToken token)
    {
        DeviceDetails device = await devices.GetAsync(deviceId, token) ?? throw new McpException("Device not found.");
        return await ping.GetStatusAsync(deviceId, [device.Address, .. device.AdditionalTargets], device.Version, token);
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Ping samples, targets and rollups. Supply UTC five-minute boundaries up to seven days apart, location and page starting at 1.")]
    public async Task<PingHistoryPage> ListPingHistory(PingHistoryQuery query, CancellationToken token)
    {
        if (!PingHistoryValidation.Valid(query)) throw new McpException("Invalid Ping history filter or time range.");
        if (await devices.GetAsync(query.DeviceId, token) is null) throw new McpException("Device not found.");
        return await history.QueryAsync(query, false, token) ?? throw new McpException("History unavailable.");
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List speed runs and trends over up to 31 days in UTC. Sort by time, download or upload.")]
    public async Task<SpeedHistoryPage> ListSpeedTests(SpeedHistoryQuery query, CancellationToken token)
    {
        if (!SpeedHistoryValidation.Valid(query)) throw new McpException("Invalid speed test filter or time range.");
        return await speed.QueryAsync(query, token);
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read progress and results for one speed run.")]
    public async Task<SpeedRunDetails> GetSpeedTest(Guid runId, CancellationToken token) =>
        await speed.GetAsync(runId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Cancel a queued or running speed test.")]
    public async Task<CancellationResult> CancelSpeedTest(Guid runId, CancellationToken token) =>
        new(await cancellation.CancelAsync(runId, token));
}

internal sealed record CancellationResult(bool Cancelled);
