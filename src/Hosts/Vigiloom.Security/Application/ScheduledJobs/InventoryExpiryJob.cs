using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Inventory;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class InventoryExpiryJob(InventoryExpiry expiry, ILogger<InventoryExpiryJob> logger) : IInventoryExpiryJob
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(CancellationToken token)
    {
        int count = await expiry.RunAsync(token);
        if (count > 0) logger.LogInformation("Expired {Count} incomplete inventory snapshots", count);
    }
}
