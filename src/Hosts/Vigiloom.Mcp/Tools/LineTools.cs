using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Clients.Platform;

namespace Vigiloom.Mcp.Tools;

internal sealed class LineTools(LineManagement line,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read LINE status, aggregation interval and destinations. No secret values are returned.")]
    public Task<LineChannelView> GetLineSettings(CancellationToken token) =>
        line.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change LINE notification delivery and aggregation, preserving the existing credentials.")]
    public async Task<Change<bool>> UpdateLineSettings(bool enabled, int aggregationSeconds, CancellationToken token) =>
        new(await line.SaveAsync(new(enabled, null, null, aggregationSeconds), http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Rename a LINE group or change its approval for notifications. Confirm the destination first.")]
    public async Task<Change<bool>> UpdateLineGroup(Guid id, string? name, bool approved, CancellationToken token) =>
        new(await line.SetGroupAsync(id, name, approved, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Send an actual test message to an approved LINE group. Confirm with the user first. Poll read_line.get_line_delivery for status.")]
    public async Task<TestDelivery> SendLineTest(Guid groupId, CancellationToken token) =>
        new(await line.EnqueueTestAsync(groupId, token) ?? throw new McpException("LINE test was not accepted."));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List recent LINE notification deliveries.")]
    public async Task<Page<LineDeliverySummary>> ListLineDeliveries(CancellationToken token, int page = 1) =>
        Page<LineDeliverySummary>.From(await line.GetRecentAsync(token), page);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Check LINE delivery status with the returned ID.")]
    public async Task<LineDeliveryView> GetLineDelivery(Guid id, CancellationToken token) =>
        await line.GetDeliveryAsync(id, token)
            ?? throw new McpException("No matching resource.");
}

internal sealed record TestDelivery(Guid Id);
