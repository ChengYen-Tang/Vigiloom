using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Infrastructure.Clients.Security;

namespace Vigiloom.Mcp.Tools;

internal sealed class InventoryTools(InventoryAccess inventory,
    IAgentOwnerResolver owners,
    InventorySettingsAccess settings,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the inventory summary and current snapshots for the active Agent.")]
    public async Task<DeviceInventoryView> GetHostInventory(Guid deviceId, CancellationToken token) =>
        await inventory.GetAsync(deviceId, (await owners.ResolveAsync(deviceId, token))?.AgentId, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Find installed software for one Agent.")]
    public Task<InventorySoftwarePage> ListHostSoftware(CancellationToken token, Guid deviceId, Guid agentId, InventorySource? source = null, string? search = null, int page = 1) =>
        inventory.GetSoftwareAsync(deviceId, agentId, source, search, page, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List processes, services or ports for an inventory source.")]
    public Task<RuntimePage> ListHostRuntime(CancellationToken token, Guid deviceId, Guid agentId, InventorySource source, string? search = null, string? state = null, string? protocol = null, int? port = null, int page = 1) =>
        inventory.GetRuntimeAsync(deviceId, agentId, source, search, state, protocol, port, page, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read paged inventory changes for a device.")]
    public Task<InventoryChangePage> ListInventoryChanges(CancellationToken token, Guid deviceId, DateTimeOffset from, DateTimeOffset until, InventorySource? source = null, string? cursor = null) =>
        inventory.GetChangesAsync(deviceId, from, until, source, cursor, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read a single chunk from an inventory snapshot.")]
    public async Task<InventorySnapshotChunkView> GetInventoryChunk(Guid deviceId, Guid agentId, InventorySource source, Guid snapshotId, int chunkIndex, CancellationToken token) =>
        await inventory.GetChunkAsync(deviceId, agentId, source, snapshotId, chunkIndex, token)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the pending OS update count. Null means unknown.")]
    public async Task<PendingUpdates> GetPendingUpdates(Guid deviceId, Guid agentId, CancellationToken token) =>
        new(await inventory.GetPendingUpdatesAsync(deviceId, agentId, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read inventory settings. Omit deviceId for platform defaults.")]
    public async Task<InventorySettingsView> GetInventorySettings(CancellationToken token, Guid? deviceId = null) =>
        await settings.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update inventory settings. Omit deviceId to change platform defaults.")]
    public async Task<InventorySettingsView> UpdateInventorySettings(CancellationToken token, InventorySettingsUpdate input, Guid? deviceId = null) =>
        await settings.UpdateAsync(deviceId, input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}

internal sealed record PendingUpdates(int? Count);
