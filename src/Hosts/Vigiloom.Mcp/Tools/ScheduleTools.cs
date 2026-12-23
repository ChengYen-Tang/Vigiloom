using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Mcp.Tools;

internal sealed class ScheduleTools(IHttpClientFactory clients, IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("List recurring platform jobs, cron expressions, previous runs and next due times. Pages of 50, starting at 1.")]
    public async Task<Rows<ScheduleInfo>> ListSchedules(CancellationToken token, int page = 1)
    {
        using HttpClient web = clients.CreateClient("web");
        return new(await web.GetFromJsonAsync<ScheduleInfo[]>($"internal/v1/schedules?page={page}", token)
            ?? throw new McpException("Schedules unavailable."));
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Check a platform job execution using its Hangfire job ID.")]
    public async Task<ScheduledRun> GetScheduledRun(string jobId, CancellationToken token)
    {
        if (!long.TryParse(jobId, out long id) || id < 1) throw new McpException("Invalid execution ID.");
        using HttpClient web = clients.CreateClient("web");
        return await web.GetFromJsonAsync<ScheduledRun>($"internal/v1/schedules/runs/{id}", token)
            ?? throw new McpException("Execution not found.");
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true)]
    [Description("Run a recurring platform job now, including its normal due checks. Confirm with the user. Poll read_schedules.get_scheduled_run using the returned jobId.")]
    public Task<ScheduleResult> TriggerSchedule(string scheduleId, CancellationToken token) => SendAsync(ScheduleAction.Trigger, scheduleId, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true)]
    [Description("Remove a recurring schedule. Confirm with the user. The owning service may register it again on restart.")]
    public Task<ScheduleResult> RemoveSchedule(string scheduleId, CancellationToken token) => SendAsync(ScheduleAction.Remove, scheduleId, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true)]
    [Description("Requeue a platform job. Confirm repeated execution and possible side effects with the user.")]
    public Task<ScheduleResult> RequeueScheduledRun(string jobId, CancellationToken token) => SendAsync(ScheduleAction.Requeue, jobId, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true)]
    [Description("Mark a platform job execution as deleted. Confirm with the user. Completed side effects are retained.")]
    public Task<ScheduleResult> DeleteScheduledRun(string jobId, CancellationToken token) => SendAsync(ScheduleAction.Delete, jobId, token);

    private async Task<ScheduleResult> SendAsync(ScheduleAction action, string id, CancellationToken token)
    {
        using HttpClient web = clients.CreateClient("web");
        using HttpResponseMessage response = await web.PostAsJsonAsync("internal/v1/schedules/actions",
            new ScheduleCommand(action, id, http.ActorId()), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ScheduleResult>(cancellationToken: token)
            ?? throw new McpException("Schedule result unavailable.");
    }
}
