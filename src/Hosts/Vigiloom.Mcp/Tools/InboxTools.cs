using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Mcp.Tools;

internal sealed class InboxTools(IAgentInboxSettings inbox,
    IAgentReplayPolicy replay,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Agent receipt retention and replay settings.")]
    public Task<AgentInboxSettingsSnapshot> GetAgentInboxSettings(CancellationToken token) =>
        inbox.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Estimate the effect of changing Agent receipt retention.")]
    public async Task<AgentInboxSettingsPreview> PreviewAgentInboxSettings(int replaySeconds, int retentionDays, string version, CancellationToken token) =>
        await inbox.PreviewAsync(replaySeconds, retentionDays, version, http.ActorId(), token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update receipt retention and replay window with the version and any required preview confirmation.")]
    public async Task<InboxChange> UpdateAgentInboxSettings(CancellationToken token, int replaySeconds, int retentionDays, string version, string? confirmationToken = null) =>
        new(await inbox.UpdateAsync(replaySeconds, retentionDays, version, confirmationToken, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Enable cleanup of expired Agent receipts. Confirm with the user first.")]
    public async Task<InboxChange> ActivateAgentInboxCleanup(string version, CancellationToken token) =>
        new(await inbox.ActivateCleanupAsync(version, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Agent replay policy and current phase.")]
    public Task<AgentReplayPolicyView> GetAgentReplayPolicy(CancellationToken token) =>
        replay.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Transition to the requested Agent replay phase using the current policy version.")]
    public async Task<AgentReplayPolicyView> ChangeAgentReplayPhase(AgentReplayPhase target, string version, CancellationToken token) =>
        await replay.TransitionAsync(target, version, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}

internal sealed record InboxChange(bool Applied);
