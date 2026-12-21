using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Infrastructure.Clients.Platform;

namespace Vigiloom.Mcp.Tools;

internal sealed class PlatformTools(PlatformStatus platform,
    JobOverview jobs,
    INotificationReader notifications)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read notification history by page, source and dates.")]
    public Task<NotificationPage> ListNotifications(NotificationQuery query, CancellationToken token) =>
        notifications.GetRecentAsync(query, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read alert episodes and recoveries by page, source and dates.")]
    public Task<AlertEpisodePage> ListAlerts(NotificationQuery query, CancellationToken token) =>
        notifications.GetEpisodesAsync(query, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read database, scheduler, worker, Agent intake and telemetry health.")]
    public Task<PlatformStatusSnapshot> GetPlatformHealth(CancellationToken token) =>
        platform.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read scheduled work and background execution status.")]
    public Task<WorkOverview> GetJobs(CancellationToken token) =>
        jobs.GetAsync(token);
}
