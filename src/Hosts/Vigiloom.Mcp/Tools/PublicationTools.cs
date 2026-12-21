using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Infrastructure.Clients.Applications;

namespace Vigiloom.Mcp.Tools;

internal sealed class PublicationTools(RemotePublicationManagement publication,
    PublicationPreviewReader preview,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read current public visibility for one device, service or group.")]
    public async Task<PublicationSettings> GetPublication(PublicationResourceKind kind, Guid id, CancellationToken token) =>
        await publication.GetAsync(Path(kind), id, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Preview the state displayed to anonymous visitors.")]
    public async Task<PublicationPreview> PreviewPublication(PublicationResourceKind kind, Guid id, CancellationToken token) =>
        await preview.ReadAsync(kind, id, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Make a device, service or group public or private. Confirm disclosure with the user.")]
    public Task<PublicationSaveResult> UpdatePublication(PublicationResourceKind kind, Guid id, PublicationChange input, CancellationToken token) =>
        publication.SaveAsync(Path(kind), id, input, http.ActorId(), token);

    private static string Path(PublicationResourceKind kind) => kind switch
    {
        PublicationResourceKind.Device => "devices",
        PublicationResourceKind.Service => "services",
        PublicationResourceKind.Group => "groups",
        _ => throw new McpException("Unsupported resource kind.")
    };
}
