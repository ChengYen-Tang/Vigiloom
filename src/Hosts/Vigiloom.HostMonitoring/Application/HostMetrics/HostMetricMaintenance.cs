using Vigiloom.Infrastructure.Scheduling.Jobs;
using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

/// <summary>Aggregates and retains metrics in the independent host database.</summary>
public sealed class HostMetricMaintenance(IDbContextFactory<HostMonitoringDbContext> contexts, ILogger<HostMetricMaintenance> logger) : IHostMetricMaintenance
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RollupAsync(CancellationToken token)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(45))
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            int? processed = await HostMetricRollupCore.RunBatchAsync(db, token);
            if (processed is null) continue;
            if (processed.Value < HostMetricRollupCore.BatchSize) break;
        }
    }

    [AutomaticRetry(Attempts = 3)]
    public async Task RetainAsync(CancellationToken token)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        await using (HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token))
            await Esxi.EsxiStore.RetainAsync(db, token);
        long samples = 0, rollups = 0;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(45))
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            (int Samples, int Rollups)? batch = await HostMetricRetentionCore.RunBatchAsync(db, token);
            if (batch is null) continue;
            (int Samples, int Rollups) removed = batch.Value;
            samples += removed.Samples;
            rollups += removed.Rollups;
            if (removed.Samples < HostMetricRetentionCore.BatchSize && removed.Rollups < HostMetricRetentionCore.BatchSize) break;
        }
        if (samples > 0 || rollups > 0)
            logger.LogInformation("Host metric retention removed {SampleCount} samples and {RollupCount} rollups", samples, rollups);
    }
}
