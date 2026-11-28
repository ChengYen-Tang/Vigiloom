using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.ScheduledJobs;

namespace Vigiloom.Security.Jobs;

internal sealed class InventoryExpirySchedule(IRecurringJobManager jobs) : IHostedService
{
    public Task StartAsync(CancellationToken token)
    {
        jobs.AddOrUpdate("vigiloom-security-inventory-expiry", Job.FromExpression<IInventoryExpiryJob>(job => job.RunAsync(CancellationToken.None), "security"),
            "*/5 * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
}
