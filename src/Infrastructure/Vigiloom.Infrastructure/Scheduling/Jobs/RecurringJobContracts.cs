using Hangfire;

namespace Vigiloom.Infrastructure.Scheduling.Jobs;

public interface INetworkPingRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    Task RunAsync(CancellationToken token);
}

public interface INetworkPingRollupJob
{
    [AutomaticRetry(Attempts = 3)]
    Task RunAsync(CancellationToken token);
}

public interface INetworkAutomaticSpeedJob
{
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface INetworkSpeedRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    Task RunAsync(CancellationToken token);
}

public interface IHostInboxRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    Task RunAsync(CancellationToken token);
}

public interface IHostMetricMaintenance
{
    [AutomaticRetry(Attempts = 3)]
    Task RetainAsync(CancellationToken token);
    [AutomaticRetry(Attempts = 3)]
    Task RollupAsync(CancellationToken token);
}

public interface IObservabilityRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    Task RunAsync(CancellationToken token);
}

public interface IObservabilityMetricRollupJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    Task RunAsync(CancellationToken token);
}

public interface IOperationsRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(10)]
    Task RunAsync(CancellationToken token);
}

public interface IAdvisoryRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IBaselineRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IDebianRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IEpssRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IIntegrityExpiryJob
{
    [AutomaticRetry(Attempts = 3)]
    Task RunAsync(CancellationToken token);
}

public interface IIntelligenceRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IInventoryExpiryJob
{
    [AutomaticRetry(Attempts = 3)]
    Task RunAsync(CancellationToken token);
}

public interface ILinuxReassessmentJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IMsrcRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface ISigmaRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface ISignatureRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IUbuntuRefreshJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}

public interface IWindowsReassessmentJob
{
    [DisableConcurrentExecution(120)]
    [AutomaticRetry(Attempts = 0)]
    Task RunAsync(CancellationToken token);
}
