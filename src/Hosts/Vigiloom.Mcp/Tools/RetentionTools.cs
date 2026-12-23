using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Clients.Platform;

namespace Vigiloom.Mcp.Tools;

internal sealed class RetentionTools(TelemetryRetentionAccess telemetry,
    AuditRetentionAccess audit,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Telemetry retention.")]
    public Task<TelemetryRetentionSnapshot> GetTelemetryRetention(CancellationToken token) =>
        telemetry.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Estimate deletion impact for a Telemetry retention change.")]
    public async Task<TelemetryRetentionPreview> PreviewTelemetryRetention(TelemetryRetentionPreviewRequest input, CancellationToken token) =>
        await telemetry.PreviewAsync(input, http.ActorId(), token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update Telemetry retention. Confirm history removal with the user before reducing retention.")]
    public async Task<TelemetryRetentionSnapshot> UpdateTelemetryRetention(TelemetryRetentionInput input, CancellationToken token) =>
        await telemetry.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Audit retention.")]
    public Task<AuditRetentionSnapshot> GetAuditRetention(CancellationToken token) =>
        audit.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Estimate deletion impact for a Audit retention change.")]
    public async Task<AuditRetentionPreview> PreviewAuditRetention(AuditRetentionPreviewRequest input, CancellationToken token) =>
        await audit.PreviewAsync(input, http.ActorId(), token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update Audit retention. Confirm history removal with the user before reducing retention.")]
    public async Task<AuditRetentionSnapshot> UpdateAuditRetention(AuditRetentionInput input, CancellationToken token) =>
        await audit.UpdateAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read application stability monitoring settings.")]
    public Task<StabilitySettingsView> GetStabilitySettings(CancellationToken token) =>
        telemetry.GetStabilityAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Update application stability monitoring settings.")]
    public async Task<Change<bool>> UpdateStabilitySettings(StabilitySettingsView input, CancellationToken token) =>
        new(await telemetry.SaveStabilityAsync(input, token));
}
