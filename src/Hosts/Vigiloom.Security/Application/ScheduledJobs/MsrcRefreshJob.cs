using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class MsrcRefreshJob(MsrcRefresh refresh, ILogger<MsrcRefreshJob> logger) : IMsrcRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        MsrcRefreshResult result = await refresh.RunDueAsync(token);
        if (result == MsrcRefreshResult.Failed) throw new InvalidOperationException("MSRC refresh failed; see source status.");
        if (result == MsrcRefreshResult.Conflict) logger.LogWarning("MSRC refresh ended with {Result}", result);
    }
}
