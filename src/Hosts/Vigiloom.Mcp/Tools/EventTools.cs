using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Clients.Activity;

namespace Vigiloom.Mcp.Tools;

internal sealed class EventTools(EventTimelineReader timeline,
    EventTimelineAudit access,
    AuditQueryReader audit,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the cross-service event timeline for up to 31 days. Filter by resource, group, source, recovery or security. Pages 1–20.")]
    public async Task<EventTimelinePage> ListEvents(EventTimelineQuery query, CancellationToken token)
    {
        EventTimelinePage result = await timeline.GetAsync(query, token);
        await access.RecordAsync(http.ActorId(), query, result.Items.Count, false, token);
        return result;
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read platform audit records in a time range, by page.")]
    public Task<OperationAuditPage> ListAuditEvents(OperationAuditQuery query, CancellationToken token) =>
        audit.QueryAsync(query, token);
}
