using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class LinuxReassessmentJob(LinuxReassessment reassessment) : ILinuxReassessmentJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken token) => reassessment.RunAsync(token);
}
