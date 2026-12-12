using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Intelligence.Advisories;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class AdvisoryRefreshJob(AdvisoryRefresh refresh, ILogger<AdvisoryRefreshJob> logger) : IAdvisoryRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        AdvisoryRefreshResult result = await refresh.RunDueAsync(token);
        if (result == AdvisoryRefreshResult.Failed)
            throw new InvalidOperationException("Advisory refresh failed; its staged import requires attention.");
        if (result == AdvisoryRefreshResult.Conflict)
            logger.LogWarning("Advisory refresh ended with {Result}", result);
    }
}
