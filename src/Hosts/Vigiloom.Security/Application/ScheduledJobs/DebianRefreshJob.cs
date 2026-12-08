using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class DebianRefreshJob(DebianRefresh refresh, ILogger<DebianRefreshJob> logger) : IDebianRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        DebianRefreshResult result = await refresh.RunDueAsync(token);
        if (result == DebianRefreshResult.Failed) throw new InvalidOperationException("Debian source refresh failed; see source status.");
        if (result == DebianRefreshResult.Conflict) logger.LogWarning("Debian source refresh ended with {Result}", result);
    }
}
