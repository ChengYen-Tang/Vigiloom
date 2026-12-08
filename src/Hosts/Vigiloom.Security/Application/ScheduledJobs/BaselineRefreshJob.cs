using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Intelligence.Baselines;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class BaselineRefreshJob(BaselineRefresh refresh, ILogger<BaselineRefreshJob> logger) : IBaselineRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        foreach (string? key in BaselineRefresh.SourceKeys)
        {
            BaselineRefreshResult result = await refresh.RunDueAsync(key, token);
            if (result is BaselineRefreshResult.Failed or BaselineRefreshResult.Conflict)
                logger.LogWarning("Baseline source {SourceKey} refresh ended with {Result}", key, result);
        }
    }
}
