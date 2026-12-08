using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Microsoft.Extensions.Logging;

namespace Vigiloom.Network.Application.PingHistory;

public sealed class NetworkPingRetentionJob(PingRetentionCleanup cleanup, ILogger<NetworkPingRetentionJob> logger) : INetworkPingRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    public async Task RunAsync(CancellationToken token)
    {
        (long samples, long rollups) = await cleanup.RunAsync(token);
        logger.LogInformation("Ping retention removed {SampleCount} samples and {RollupCount} rollups", samples, rollups);
    }
}

public sealed class NetworkPingRollupJob(PingRollupBackfill backfill) : INetworkPingRollupJob
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(CancellationToken token)
    {
        for (int batch = 0; batch < 20; batch++)
            if (await backfill.RunBatchAsync(token) < PingRollupBackfill.BatchSize) break;
    }
}
