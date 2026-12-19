using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Network.Application;
using Vigiloom.Network.Application.SpeedTests;
using Vigiloom.Network.Application.PingHistory;

namespace Vigiloom.Network;

internal abstract class PollingWorker<T>(IServiceScopeFactory scopes, ILogger logger, TimeSpan interval, NetworkDiagnostics? diagnostics = null, bool isPing = false) : BackgroundService where T : notnull
{
    protected abstract Task RunAsync(T worker, CancellationToken token);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(interval);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                await RunAsync(scope.ServiceProvider.GetRequiredService<T>(), stoppingToken);
                diagnostics?.Record(isPing, null);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { diagnostics?.Record(isPing, error); logger.LogWarning(error, "Network worker {Worker} failed; retrying.", typeof(T).Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class PingWorker(IServiceScopeFactory scopes, ILogger<PingWorker> logger, NetworkDiagnostics diagnostics, TimeProvider clock) : PollingWorker<PingRunner>(scopes, logger, TimeSpan.FromSeconds(1), diagnostics, true)
{
    private string? revision;
    private long lastRefresh;

    protected override async Task RunAsync(PingRunner worker, CancellationToken token)
    {
        // DeviceChangeHandler applies changes to the shared SQL state. Periodically repair missed events.
        bool refresh = revision is null || clock.GetElapsedTime(lastRefresh) >= TimeSpan.FromSeconds(30);
        string? previous = revision;
        if (refresh) revision = null; // A failed catalog read may already have applied some batches.
        revision = await worker.RunOnceAsync(token, previous, refresh);
        if (refresh) lastRefresh = clock.GetTimestamp();
    }
}
internal sealed class SpeedWorker(IServiceScopeFactory scopes, ILogger<SpeedWorker> logger, NetworkDiagnostics diagnostics) : PollingWorker<SpeedRunner>(scopes, logger, TimeSpan.FromSeconds(1), diagnostics)
{
    protected override Task RunAsync(SpeedRunner worker, CancellationToken token) => worker.RunOnceAsync(token);
}
internal sealed class WorkDispatcher(IServiceScopeFactory scopes, ILogger<WorkDispatcher> logger) : PollingWorker<OutboxDispatcher>(scopes, logger, TimeSpan.FromSeconds(2))
{
    protected override Task RunAsync(OutboxDispatcher worker, CancellationToken token) => worker.DispatchAsync(token);
}
internal sealed class SpeedSchedule(IRecurringJobManager jobs) : IHostedService
{
    public Task StartAsync(CancellationToken token)
    {
        jobs.AddOrUpdate("vigiloom-speed-test", Job.FromExpression<INetworkAutomaticSpeedJob>(job => job.RunAsync(CancellationToken.None), "network"),
            "* * * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
}

internal sealed class NetworkMaintenanceSchedule(IRecurringJobManager jobs) : IHostedService
{
    public Task StartAsync(CancellationToken token)
    {
        RecurringJobOptions options = new() { TimeZone = TimeZoneInfo.Utc };
        jobs.AddOrUpdate("vigiloom-ping-retention", Job.FromExpression<INetworkPingRetentionJob>(job => job.RunAsync(CancellationToken.None), "network"), Cron.Hourly(), options);
        jobs.AddOrUpdate("vigiloom-speed-retention", Job.FromExpression<INetworkSpeedRetentionJob>(job => job.RunAsync(CancellationToken.None), "network"), Cron.Hourly(), options);
        jobs.AddOrUpdate("vigiloom-ping-rollup-backfill", Job.FromExpression<INetworkPingRollupJob>(job => job.RunAsync(CancellationToken.None), "network"), "* * * * *", options);
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
}
