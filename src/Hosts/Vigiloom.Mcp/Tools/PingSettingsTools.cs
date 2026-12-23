using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Network;

namespace Vigiloom.Mcp.Tools;

internal sealed class PingSettingsTools(IPingSettings settings,
    IPingRetentionSettings retention,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the current Ping schedule and version.")]
    public Task<PingSettingsSnapshot> GetPingSettings(CancellationToken token) =>
        settings.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update Ping scheduling with the current version.")]
    public async Task<PingSettingsSnapshot> UpdatePingSettings(PingSettingsInput input, CancellationToken token) =>
        await settings.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Ping history retention and cleanup status.")]
    public Task<PingRetentionSnapshot> GetPingRetention(CancellationToken token) =>
        retention.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Preview affected Ping results before reducing retention.")]
    public async Task<PingRetentionPreview> PreviewPingRetention(PingRetentionPreviewRequest input, CancellationToken token) =>
        await retention.PreviewAsync(input, http.ActorId(), token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change Ping retention. Confirm potential history deletion with the user and supply the preview confirmation when reducing retention.")]
    public async Task<PingRetentionSnapshot> UpdatePingRetention(PingRetentionInput input, CancellationToken token) =>
        await retention.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}
