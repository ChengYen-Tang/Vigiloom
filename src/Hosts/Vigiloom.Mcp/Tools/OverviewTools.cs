using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Overview;

namespace Vigiloom.Mcp.Tools;

internal sealed class OverviewTools(WorkspaceOverviewReader overview,
    WorkspaceAlertHistory alerts,
    SourceDirectory sources)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Ping, Agent and application counts and highlights. Omit groupId for all groups excluding Self.")]
    public Task<WorkspaceOverview> GetWorkspace(CancellationToken token, Guid? groupId = null) =>
        overview.ReadAsync(token, groupId);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List recent Ping and application health incidents for a group over up to 31 days.")]
    public async Task<Page<WorkspaceAlert>> ListWorkspaceAlerts(CancellationToken token, DateTimeOffset from, DateTimeOffset until, Guid? groupId = null, int page = 1)
    {
        if (until <= from || until - from > TimeSpan.FromDays(31)) throw new McpException("Invalid alert history range.");
        return Page<WorkspaceAlert>.From(await alerts.ReadAsync(groupId, from, until, token), page);
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Find telemetry source IDs for registration or relinking. Select an active, unbound source.")]
    public async Task<Rows<ServiceSourceSummary>> ListTelemetrySources(CancellationToken token, int page = 1) =>
        new(await sources.ListAsync(page, token));
}
