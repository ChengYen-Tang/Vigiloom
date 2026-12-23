using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Infrastructure.Clients.HostMonitoring;

namespace Vigiloom.Mcp.Tools;

internal sealed class AgentPolicyTools(IAgentSettings settings,
    IAgentMetricSettings metrics,
    IAgentQueueCapacitySettings capacity,
    IAgentSettingsStatusReader status,
    IAgentQueueCapacityStatusReader queue,
    RemoteInventoryStatus inventory,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Agent collection and heartbeat settings. Omit deviceId for platform defaults.")]
    public async Task<AgentSettingsView> GetAgentSettings(CancellationToken token, Guid? deviceId = null) =>
        await settings.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update Agent collection and heartbeat settings with their current version. Omitting deviceId changes platform defaults.")]
    public async Task<AgentSettingsView> UpdateAgentSettings(CancellationToken token, AgentSettingsUpdate input, Guid? deviceId = null) =>
        await settings.UpdateAsync(deviceId, input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read performance sampling settings. Omit deviceId for platform defaults.")]
    public async Task<AgentMetricSettingsView> GetAgentMetricSettings(CancellationToken token, Guid? deviceId = null) =>
        await metrics.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update performance sampling settings with their current version. Omitting deviceId changes platform defaults.")]
    public async Task<AgentMetricSettingsView> UpdateAgentMetricSettings(CancellationToken token, AgentMetricSettingsUpdate input, Guid? deviceId = null) =>
        await metrics.UpdateAsync(deviceId, input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read local Agent queue capacity. Omit deviceId for platform defaults.")]
    public async Task<AgentQueueCapacityView> GetAgentQueueCapacity(CancellationToken token, Guid? deviceId = null) =>
        await capacity.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update local Agent queue capacity with their current version. Omitting deviceId changes platform defaults.")]
    public async Task<AgentQueueCapacityView> UpdateAgentQueueCapacity(CancellationToken token, AgentQueueCapacityUpdate input, Guid? deviceId = null) =>
        await capacity.UpdateAsync(deviceId, input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Check whether the Agent applied the collection settings.")]
    public async Task<AgentSettingsStatus> GetAgentSettingsStatus(Guid deviceId, CancellationToken token) =>
        await status.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Check whether the Agent applied the queue capacity settings.")]
    public async Task<AgentQueueCapacityStatus> GetAgentQueueCapacityStatus(Guid deviceId, CancellationToken token) =>
        await queue.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Check whether the Agent applied the inventory settings.")]
    public async Task<InventorySettingsStatus> GetInventorySettingsStatus(Guid deviceId, CancellationToken token) =>
        await inventory.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");
}
