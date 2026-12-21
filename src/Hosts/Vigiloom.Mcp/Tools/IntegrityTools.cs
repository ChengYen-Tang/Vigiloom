using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Infrastructure.Clients.Security;
using Vigiloom.Infrastructure.Clients.Packages;

namespace Vigiloom.Mcp.Tools;

internal sealed class IntegrityTools(IntegrityAccess integrity,
    IntegritySettingsAccess settings,
    IDeviceInventoryAgent owners,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read file integrity monitoring status for a device.")]
    public async Task<DeviceIntegrityView> GetIntegrity(Guid deviceId, CancellationToken token)
    {
        (bool Exists, Guid? AgentId) owner = await owners.ResolveAsync(deviceId, token);
        if (!owner.Exists) throw new McpException("Device not found.");
        return await integrity.GetAsync(deviceId, owner.AgentId, token);
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read changes within a time range, optionally limited to one scope.")]
    public Task<IntegrityChangePage> ListIntegrityChanges(CancellationToken token, Guid deviceId, DateTimeOffset from, DateTimeOffset until, Guid? scopeId = null, string? cursor = null) =>
        integrity.GetChangesAsync(deviceId, from, until, scopeId, cursor, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read one file integrity snapshot chunk for the device’s current Agent.")]
    public async Task<IntegritySnapshotChunkView> GetIntegrityChunk(Guid deviceId, Guid scopeId, Guid snapshotId, int chunkIndex, CancellationToken token)
    {
        (bool Exists, Guid? AgentId) owner = await owners.ResolveAsync(deviceId, token);
        if (owner.AgentId is not Guid agentId) throw new McpException("Agent not found.");
        return await integrity.GetChunkAsync(deviceId, agentId, scopeId, snapshotId, chunkIndex, token)
            ?? throw new McpException("Snapshot not found.");
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List integrity monitoring scopes with their versions.")]
    public async Task<Page<IntegrityScopeView>> ListIntegrityScopes(CancellationToken token, Guid deviceId, int page = 1) =>
        Page<IntegrityScopeView>.From(await settings.ListAsync(deviceId, token) ?? throw new McpException("Device not found."), page);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Start monitoring a file integrity scope.")]
    public Task<IntegrityConfigurationResult> CreateIntegrityScope(Guid deviceId, IntegrityScopeInput input, CancellationToken token) =>
        settings.CreateAsync(deviceId, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Edit a monitored integrity scope.")]
    public Task<IntegrityConfigurationResult> UpdateIntegrityScope(Guid deviceId, Guid scopeId, IntegrityScopeInput input, string version, CancellationToken token) =>
        settings.UpdateAsync(deviceId, scopeId, input, version, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Stop monitoring an integrity scope.")]
    public Task<IntegrityConfigurationResult> RetireIntegrityScope(Guid deviceId, Guid scopeId, string version, CancellationToken token) =>
        settings.RetireAsync(deviceId, scopeId, version, http.ActorId(), token);
}
