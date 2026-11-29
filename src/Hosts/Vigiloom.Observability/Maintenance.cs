using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability;

internal sealed class ObservabilityMaintenanceSchedule(IRecurringJobManager jobs) : IHostedService
{
    public Task StartAsync(CancellationToken token)
    {
        var options = new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc };
        jobs.AddOrUpdate("vigiloom-telemetry-retention", Job.FromExpression<IObservabilityRetentionJob>(job => job.RunAsync(CancellationToken.None), "observability"), Cron.Hourly(), options);
        jobs.AddOrUpdate("vigiloom-metric-rollup", Job.FromExpression<IObservabilityMetricRollupJob>(job => job.RunAsync(CancellationToken.None), "observability"), Cron.Minutely(), options);
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
}
