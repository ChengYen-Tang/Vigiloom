using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Management;

namespace Vigiloom.Mcp.Tools;

internal sealed class HealthTools(HealthAdmin health,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read allowed destinations for application health checks.")]
    public Task<HealthNetworkPolicySnapshot> GetHealthNetworks(CancellationToken token) =>
        health.GetNetworksAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read previous allowed network settings.")]
    public async Task<Rows<HealthNetworkRevisionSnapshot>> ListHealthNetworkRevisions(CancellationToken token, int page = 1) =>
        new(await health.ListRevisionsAsync(page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change the permitted application monitoring networks. Confirm scope with the user first.")]
    public async Task<HealthNetworkPolicySnapshot> UpdateHealthNetworks(HealthNetworkPolicyInput input, CancellationToken token) =>
        await health.UpdateNetworksAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read a health target and its current version.")]
    public async Task<HealthTargetSnapshot> GetHealthTarget(Guid targetId, CancellationToken token) =>
        await health.GetTargetAsync(targetId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List health targets for a monitored application.")]
    public async Task<Rows<HealthTargetSnapshot>> ListHealthTargets(CancellationToken token, Guid serviceId, int page = 1) =>
        new(await health.ListTargetsAsync(serviceId, page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read recent application check results.")]
    public async Task<Rows<HealthCheckObservation>> ListLatestHealthChecks(CancellationToken token, Guid serviceId, int page = 1) =>
        new(await health.LatestAsync(serviceId, page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Configure an application health target.")]
    public Task<HealthTargetResult> CreateHealthTarget(CreateHealthTargetInput input, CancellationToken token) =>
        health.CreateAsync(input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Edit or disable a monitored health target.")]
    public Task<HealthTargetResult> UpdateHealthTarget(Guid targetId, HealthTargetInput input, CancellationToken token) =>
        health.UpdateAsync(targetId, input, http.ActorId(), token);
}
