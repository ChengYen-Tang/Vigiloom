using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class EpssRefreshJob(EpssRefresh refresh, ILogger<EpssRefreshJob> logger) : IEpssRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        EpssRefreshResult result = await refresh.RunDueAsync(token);
        if (result == EpssRefreshResult.Failed) throw new InvalidOperationException("EPSS refresh failed; see source status.");
        if (result == EpssRefreshResult.Conflict) logger.LogWarning("EPSS refresh ended with {Result}", result);
    }
}
