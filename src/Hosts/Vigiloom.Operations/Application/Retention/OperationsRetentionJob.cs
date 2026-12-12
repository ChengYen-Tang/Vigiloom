using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Microsoft.Extensions.Logging;
using Vigiloom.Operations.Application.Timeline;

namespace Vigiloom.Operations.Application.Retention;

/// <summary>Runs Operations-owned history cleanup from its Hangfire queue.</summary>
public sealed class OperationsRetentionJob(AuditRetentionCleanup cleanup, TimelineLogCleanup timeline, ILogger<OperationsRetentionJob> logger, NetworkDiagnosticsStore? diagnostics = null, FailedJobRetention? failedJobs = null) : IOperationsRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    public async Task RunAsync(CancellationToken token)
    {
        long removed = await cleanup.RunAsync(token);
        logger.LogInformation("Operations retention removed {Count} records", removed);
        long summaries = await timeline.RunAsync(token);
        logger.LogInformation("Log retention removed {Count} timeline summaries", summaries);
        if (failedJobs is not null)
            logger.LogInformation("Failed job retention removed {Count} jobs", await failedJobs.RunAsync(token));
        if (diagnostics is not null) await diagnostics.CleanupExpiredAsync(token);
    }
}
