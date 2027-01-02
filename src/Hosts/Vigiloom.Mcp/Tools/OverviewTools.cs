using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Clients.Overview;

namespace Vigiloom.Mcp.Tools;

internal sealed class OverviewTools(WorkspaceOverviewReader overview,
    WorkspaceAlertHistory alerts, ReceptionManagement reception)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Ping, Agent and application counts. Omit groupId to exclude Self. Supply hours (1 or 24) for up to 3 recent changes per signal, top 10 Agent hosts by latest usage (rankBy defaults to Cpu) and up to 10 services by affected time instead of the group list.")]
    public async Task<WorkspaceOverview> GetWorkspace(CancellationToken token, Guid? groupId = null,
        int? hours = null, HostRanking? rankBy = null)
    {
        if (hours is null && rankBy is null) return await overview.ReadAsync(token, groupId);
        if (hours is not (1 or 24) || rankBy is { } rank && !Enum.IsDefined(rank))
            throw new McpException("Use hours 1 or 24 with optional rankBy Cpu, Memory or Disk.");

        WorkspaceOverview result = await overview.ReadAsync(token, groupId, includeGroups: false, dashboardHours: hours);
        OverviewInsights data = result.Insights ?? throw new McpException("Dashboard unavailable.");
        Func<HostLoad, double?> usage = rankBy switch
        {
            HostRanking.Memory => row => row.Memory,
            HostRanking.Disk => row => row.Disk,
            _ => row => row.Cpu
        };
        return result with
        {
            Ping = InRange(result.Ping),
            Agents = InRange(result.Agents),
            Services = InRange(result.Services),
            Insights = data with
            {
                Hosts = data.Hosts?.Where(row => usage(row).HasValue).OrderByDescending(usage)
                    .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).Take(10).ToArray(),
                Services = data.Services?.Where(row => row.Observed > TimeSpan.Zero).OrderByDescending(row => row.Affected)
                    .ThenBy(row => row.Observed).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).Take(10).ToArray()
            }
        };

        WorkspaceSection InRange(WorkspaceSection section) => section with
        {
            RecentChanges = section.RecentChanges.Where(change => change.At >= data.From && change.At < data.Until).ToArray()
        };
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List recent Ping and application health incidents for a group over up to 31 days.")]
    public async Task<Page<WorkspaceAlert>> ListWorkspaceAlerts(CancellationToken token, DateTimeOffset from, DateTimeOffset until, Guid? groupId = null, int page = 1)
    {
        if (until <= from || until - from > TimeSpan.FromDays(31)) throw new McpException("Invalid alert history range.");
        return Page<WorkspaceAlert>.From(await alerts.ReadAsync(groupId, from, until, token), page);
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read telemetry rejection counts by reason.")]
    public async Task<Rows<ReceptionRejectionCount>> GetTelemetryRejections(CancellationToken token) =>
        new(await reception.RejectionsAsync(token));
}

internal enum HostRanking { Cpu, Memory, Disk }
