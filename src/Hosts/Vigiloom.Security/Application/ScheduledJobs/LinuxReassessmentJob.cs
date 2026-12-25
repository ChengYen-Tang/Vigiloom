using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.Common;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Application.ScheduledJobs;

public sealed class LinuxReassessmentJob(LinuxReassessment reassessment, Vulnerabilities.Fedora.FedoraReassessment fedora) : ILinuxReassessmentJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        await reassessment.RunAsync(token);
        await fedora.RunAsync(token);
    }
}
