using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Microsoft.Extensions.Logging;

namespace Vigiloom.HostMonitoring.Application;

public sealed class HostInboxRetentionJob(HostInboxCleanup cleanup, HostLogIdentityCleanup identities, HostWorkRetention work,
    ILogger<HostInboxRetentionJob> logger) : IHostInboxRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(CancellationToken token)
    {
        int count = await cleanup.RunAsync(token);
        logger.LogInformation("Removed {Count} expired Agent receipts", count);
        int removedIds = await identities.RunAsync(token);
        logger.LogInformation("Removed {Count} obsolete host Log identities", removedIds);
        int removedWork = await work.RunAsync(token);
        logger.LogInformation("Removed {Count} completed Host work records", removedWork);
    }
}
