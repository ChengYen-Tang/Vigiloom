using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

using Microsoft.Extensions.Logging;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class UbuntuRefreshJob(UbuntuRefresh refresh, ILogger<UbuntuRefreshJob> logger) : IUbuntuRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        UbuntuRefreshResult result = await refresh.RunDueAsync(token);
        if (result == UbuntuRefreshResult.Failed) throw new InvalidOperationException("Ubuntu OSV refresh failed; see source status.");
        if (result == UbuntuRefreshResult.Conflict) logger.LogWarning("Ubuntu OSV refresh ended with {Result}", result);
    }
}
