using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.SpeedTests;

namespace Vigiloom.Mcp.Tools;

internal sealed class SpeedSettingsTools(ISpeedSettings settings,
    ISpeedRetentionSettings retention,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the current Speed schedule and version.")]
    public Task<SpeedSettingsSnapshot> GetSpeedSettings(CancellationToken token) =>
        settings.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update Speed scheduling with the current version.")]
    public async Task<SpeedSettingsSnapshot> UpdateSpeedSettings(SpeedSettingsInput input, CancellationToken token) =>
        await settings.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Speed history retention and cleanup status.")]
    public Task<SpeedRetentionSnapshot> GetSpeedRetention(CancellationToken token) =>
        retention.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Preview affected Speed results before reducing retention.")]
    public async Task<SpeedRetentionPreview> PreviewSpeedRetention(SpeedRetentionPreviewRequest input, CancellationToken token) =>
        await retention.PreviewAsync(input.Days, input.Version, http.ActorId(), token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change Speed retention. Confirm potential history deletion with the user and supply the preview confirmation when reducing retention.")]
    public async Task<SpeedRetentionSnapshot> UpdateSpeedRetention(SpeedRetentionInput input, CancellationToken token) =>
        await retention.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}
