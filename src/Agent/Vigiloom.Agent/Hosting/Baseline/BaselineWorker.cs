using System.ComponentModel;
using System.Security.Cryptography;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Agent.Core.Baseline;

namespace Vigiloom.Agent.Hosting.Baseline;

/// <summary>Periodically records reviewed read-only checks in the existing Agent queue.</summary>
internal sealed class BaselineWorker(AgentBaselineSettingsRuntime settings, AgentMetricSettingsRuntime metrics,
    SamplingBudgetCoordinator budget, IConfiguration configuration, TimeProvider clock, ILogger<BaselineWorker> logger,
    IMetricResourceMonitor? resourceMonitor = null,
    Func<BaselineCheck, CancellationToken, Task<(string OperatingSystem, BaselineObservation Result)>>? collectOverride = null, AgentModuleFailures? failures = null, AgentSettingsRuntime? features = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AgentSettingsOwner? active = null;
        IAsyncDisposable? ownership = null;
        string? revision = null;
        DateTimeOffset next = DateTimeOffset.MinValue;
        using IMetricResourceMonitor resources = resourceMonitor ?? new MetricResourceMonitor();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (features?.Current.IsEnabled(AgentFeatures.Baseline) == false)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken); }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                    continue;
                }
                try
                {
                    string? directory = configuration["Vigiloom:Agent:StateDirectory"];
                    string? server = configuration["Vigiloom:Agent:Server"];
                    if (!string.IsNullOrWhiteSpace(directory) && Uri.TryCreate(server, UriKind.Absolute, out Uri? uri))
                    {
                        IdentityVault vault = new(directory);
                        AgentSettingsOwner? owner = await AgentSettingsClient.GetOwnerAsync(vault, uri, stoppingToken);
                        if (owner != active)
                        {
                            if (ownership is not null) await ownership.DisposeAsync();
                            ownership = owner is null ? null : vault.AcquireBaselineOwnership();
                            active = owner;
                            revision = null;
                            next = DateTimeOffset.MinValue;
                        }
                        AgentSavedBaselineSettings? saved = owner is null ? null : settings.ApplyForOwner(owner, clock.GetUtcNow());
                        AgentMetricSettings? metricPolicy = owner is null ? null : metrics.ForOwner(owner);
                        if (owner is not null && saved is not null && metricPolicy is not null)
                        {
                            if (revision != saved.Snapshot.Revision) { revision = saved.Snapshot.Revision; next = DateTimeOffset.MinValue; }
                            if (clock.GetUtcNow() >= next)
                            {
                                using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30), clock);
                                using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
                                bool queued;
                                try { queued = await CollectAsync(vault, owner, saved, resources, cancellation.Token); }
                                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                                {
                                    failures?.Record(owner, AgentModule.Baseline);
                                    logger.LogWarning("Agent baseline collection timed out; it will be retried.");
                                    queued = false;
                                }
                                next = clock.GetUtcNow().AddSeconds(queued ? saved.Snapshot.ScanIntervalSeconds : 60);
                            }
                        }
                    }
                    else if (active is not null)
                    {
                        if (ownership is not null) await ownership.DisposeAsync();
                        ownership = null;
                        active = null;
                        revision = null;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                    UnauthorizedAccessException or CryptographicException or System.Data.Common.DbException or Win32Exception or PlatformNotSupportedException)
                {
                    failures?.Record(active, AgentModule.Baseline, ex);
                    logger.LogWarning("Agent baseline collection failed: {ErrorType}.", ex.GetType().Name);
                    next = clock.GetUtcNow().AddMinutes(1);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally { if (ownership is not null) await ownership.DisposeAsync(); }
    }

    private async Task<bool> CollectAsync(IdentityVault vault, AgentSettingsOwner owner, AgentSavedBaselineSettings saved,
        IMetricResourceMonitor resources, CancellationToken token)
    {
        if (saved.Snapshot.Checks.Count == 0) return true;
        await using IAsyncDisposable lease = await budget.AcquireAsync(token);
        AgentMetricSettings? metricPolicy = metrics.ForOwner(owner);
        if (metricPolicy is null || settings.ForOwner(owner)?.Snapshot.Revision != saved.Snapshot.Revision) return false;
        budget.Cpu.SetAllowance(TimeSpan.FromMilliseconds(metricPolicy.CpuMillisecondsPerMinute));
        budget.Io.SetAllowance((ulong)metricPolicy.IoLimitMiBPerMinute * 1024 * 1024);
        if (budget.Cpu.Delay() > TimeSpan.Zero || budget.Io.Delay() > TimeSpan.Zero ||
            SamplingMemoryBudget.IsExceeded(resources.ReadWorkingSetBytes(), (long)metricPolicy.WorkingSetLimitMiB * 1024 * 1024)) return false;
        TimeSpan cpu = resources.ReadCpuTime();
        Core.Metrics.ProcessIoSnapshot io = await resources.ReadIoAsync(token);
        try
        {
            List<BaselineResult> items = new(saved.Snapshot.Checks.Count);
            foreach (BaselineSelection? selection in saved.Snapshot.Checks)
            {
                (string system, BaselineObservation observation) = collectOverride is null
                    ? await BaselineCollector.ReadAsync(selection.Check, token) : await collectOverride(selection.Check, token);
                items.Add(new(selection.SourceId, selection.RevisionId, selection.ActivationVersion, selection.Check.Id,
                    clock.GetUtcNow().ToUniversalTime(), system.Length <= 128 ? system : "unknown", observation.Outcome, observation.Evidence));
            }
            if (settings.ForOwner(owner)?.Snapshot.Revision != saved.Snapshot.Revision) return false;
            DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
            BaselineBatch batch = new(BaselineBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, items);
            byte[] payload = BaselineBatchCodec.Serialize(batch);
            EnqueueResult queued = await new DurableBatchQueue(vault, owner.AgentId).EnqueueManyForOwnerAsync(
                [new QueuedBatch(batch.BatchId, now, items.Count, payload)], owner, token);
            if (queued is EnqueueResult.Queued or EnqueueResult.AlreadyQueued)
            {
                if (items.Any(item => item.Outcome is BaselineOutcome.PermissionDenied or BaselineOutcome.Error))
                    failures?.Record(owner, AgentModule.Baseline);
                else failures?.ReportSuccess(owner, AgentModule.Baseline);
                return true;
            }
            logger.LogWarning("Agent baseline result was not queued: {Status}.", queued);
            return false;
        }
        finally
        {
            try { budget.Io.Record(io, await resources.ReadIoAsync(CancellationToken.None)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Win32Exception or PlatformNotSupportedException)
            { budget.Io.MarkUnknown(); }
            try { budget.Cpu.Record(cpu, resources.ReadCpuTime()); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
            { budget.Cpu.MarkUnknown(); }
        }
    }
}
