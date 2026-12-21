using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Jobs;

namespace Vigiloom.Web.Scheduling;

internal static class ScheduleEndpoints
{
    public static void MapScheduledWork(this WebApplication app)
    {
        RouteGroupBuilder route = app.MapGroup("/internal/v1/schedules");
        route.MapGet("/", (JobStorage storage, int page) =>
        {
            if (page < 1 || page > int.MaxValue / 50) return Results.BadRequest();
            using IStorageConnection connection = storage.GetConnection();
            return Results.Ok(connection.GetRecurringJobs().Where(job => !job.Removed && IsPlatformJob(job.Job))
                .OrderBy(job => job.Id, StringComparer.Ordinal).Skip((page - 1) * 50).Take(50)
                .Select(job => new ScheduleInfo(job.Id, job.Cron, job.TimeZoneId, job.Queue, job.NextExecution,
                    job.LastJobId, job.LastJobState)).ToArray());
        });
        route.MapGet("/runs/{jobId}", (JobStorage storage, string jobId) =>
        {
            if (!ValidId(jobId)) return Results.BadRequest();
            using IStorageConnection connection = storage.GetConnection();
            JobData? job = connection.GetJobData(jobId);
            return job != null && IsPlatformJob(job.Job)
                ? Results.Ok(new ScheduledRun(jobId, job.State, job.CreatedAt)) : Results.NotFound();
        });
        route.MapPost("/actions", ExecuteAsync);
    }

    private static bool IsPlatformJob(Job? job) => job is not null &&
        job.Type.Assembly == typeof(INetworkAutomaticSpeedJob).Assembly &&
        job.Type.Namespace == typeof(INetworkAutomaticSpeedJob).Namespace;

    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    private static async Task<IResult> ExecuteAsync(ScheduleCommand input, JobStorage storage, IRecurringJobManager recurring,
        IBackgroundJobClient jobs, DashboardAuditStore audit, ILogger<DashboardAuditStore> logger, CancellationToken token)
    {
        if (!ValidId(input.Id) || input.ActorId.Version != 7 || !Enum.IsDefined(input.Action)) return Results.BadRequest();
        string action = input.Action switch
        {
            ScheduleAction.Trigger => "/recurring/trigger",
            ScheduleAction.Remove => "/recurring/remove",
            ScheduleAction.Requeue => "/jobs/actions/requeue",
            ScheduleAction.Delete => "/jobs/actions/delete",
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        using (IStorageConnection connection = storage.GetConnection())
        {
            Job? job = input.Action is ScheduleAction.Trigger or ScheduleAction.Remove
                ? connection.GetRecurringJobs([input.Id]).FirstOrDefault(entry => !entry.Removed)?.Job
                : connection.GetJobData(input.Id)?.Job;
            if (!IsPlatformJob(job)) return Results.NotFound();
        }

        long[] ids = await audit.BeginAsync(input.ActorId, action, [input.Id], token);
        string outcome = "unknown";
        try
        {
            string? jobId = input.Id;
            bool accepted;
            switch (input.Action)
            {
                case ScheduleAction.Trigger:
                    jobId = ((IRecurringJobManagerV2)recurring).TriggerJob(input.Id);
                    accepted = jobId is not null;
                    break;
                case ScheduleAction.Remove:
                    recurring.RemoveIfExists(input.Id);
                    jobId = null;
                    accepted = true;
                    break;
                case ScheduleAction.Requeue:
                    accepted = jobs.Requeue(input.Id);
                    break;
                default:
                    accepted = jobs.Delete(input.Id);
                    break;
            }
            outcome = accepted ? "accepted" : "rejected";
            return Results.Ok(new ScheduleResult(accepted, jobId));
        }
        finally
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
            try { await audit.CompleteAsync(ids, outcome, deadline.Token); }
            catch (Exception error) { logger.LogError(error, "Could not finalize the scheduling audit."); }
        }
    }
}
