using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Intelligence;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class IntelligenceRefreshJob(IntelligenceRefresh refresh, ILogger<IntelligenceRefreshJob> logger) : IIntelligenceRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        IntelligenceRefreshResult result = await refresh.RunDueAsync(token);
        if (result == IntelligenceRefreshResult.Failed)
            throw new InvalidOperationException("Intelligence source refresh failed; see source status for details.");
        if (result == IntelligenceRefreshResult.Conflict)
            logger.LogWarning("Intelligence source refresh ended with {Result}", result);
    }
}
