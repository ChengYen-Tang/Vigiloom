using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.HostMonitoring.Application.HostMetrics;

namespace Vigiloom.HostMonitoring;

internal sealed class HostMetricMaintenanceSchedule(IRecurringJobManager jobs) : IHostedService
{
    public Task StartAsync(CancellationToken token)
    {
        jobs.RemoveIfExists("vigiloom-host-metric-rollup");
        jobs.RemoveIfExists("vigiloom-host-metric-retention");
        jobs.RemoveIfExists("vigiloom-agent-inbox-retention");
        jobs.AddOrUpdate("vigiloom-host-service-metric-rollup", Job.FromExpression<IHostMetricMaintenance>(job => job.RollupAsync(CancellationToken.None), "host"),
            Cron.Minutely(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        jobs.AddOrUpdate("vigiloom-host-service-metric-retention", Job.FromExpression<IHostMetricMaintenance>(job => job.RetainAsync(CancellationToken.None), "host"),
            Cron.Minutely(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
}
