using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Infrastructure.Clients.Packages;

namespace Vigiloom.Mcp.Tools;

internal sealed class PackageTools(IAgentAssignments assignments,
    IAgentPackageQuery packages,
    RemoteAgentReleases releases,
    IAgentPackageLibrary library,
    IAgentOwnerResolver owners,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Find locally available Agent packages and their supported platforms.")]
    public Task<AgentPackagePage> ListAgentPackages(CancellationToken token, int page = 1) =>
        packages.GetAsync(page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the published Agent release catalog and available architectures.")]
    public Task<AgentReleasePage> ListAgentReleases(CancellationToken token, int page = 1) =>
        releases.GetAsync(page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Download a release asset into the server package cache.")]
    public async Task<PackageDownload> CacheAgentPackage(string version, string runtimeIdentifier, CancellationToken token) =>
        new(await library.CacheAsync(version, runtimeIdentifier, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Remove a local package if it is not in use. Confirm with the user first.")]
    public async Task<PackageRemoval> RemoveAgentPackage(Guid packageId, CancellationToken token) =>
        new(await library.RemoveAsync(packageId, token));

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Resolve the active Agent ID and device generation for a monitored device.")]
    public async Task<InventoryOwner> GetDeviceAgent(Guid deviceId, CancellationToken token) =>
        await owners.ResolveAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read current and assigned Agent versions, revision, update ID and latest update result.")]
    public async Task<AgentVersionAssignmentView> GetAgentVersion(Guid agentId, CancellationToken token) =>
        await assignments.GetAsync(agentId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Upgrade or roll back an Agent to a cached package. Confirm the target version and device with the user first. Pass null packageId to clear the assignment. Poll query_devices.get_agent_version for progress.")]
    public async Task<AssignmentChange> AssignAgentVersion(Guid agentId, Guid? packageId, string revision, CancellationToken token)
    {
        VersionAssignmentResult result = await assignments.SetAsync(agentId, packageId, revision, http.ActorId(), token);
        AgentVersionAssignmentView? current = result == VersionAssignmentResult.Saved ? await assignments.GetAsync(agentId, token) : null;
        return new(result, agentId, current);
    }
}

internal sealed record PackageDownload(bool Cached);
internal sealed record PackageRemoval(AgentPackageRemovalResult Status);
internal sealed record AssignmentChange(VersionAssignmentResult Status, Guid AgentId, AgentVersionAssignmentView? Current);
