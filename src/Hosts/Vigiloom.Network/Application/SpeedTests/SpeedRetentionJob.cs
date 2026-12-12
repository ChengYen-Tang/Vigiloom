using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Microsoft.Extensions.Logging;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed class NetworkSpeedRetentionJob(SpeedRetentionCleanup cleanup, ILogger<NetworkSpeedRetentionJob> logger) : INetworkSpeedRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(CancellationToken token)
    {
        int count = await cleanup.RunAsync(token);
        logger.LogInformation("Speed retention cleanup removed {Count} expired results", count);
    }
}
