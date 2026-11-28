using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class WindowsReassessmentJob(WindowsReassessment reassessment)
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken token) => reassessment.RunAsync(token);
}
