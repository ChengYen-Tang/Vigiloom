using System.ComponentModel;
using System.Security.Cryptography;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting.Inventory;

/// <summary>Serializes inventory sources and resumes their durable generation before collecting another.</summary>
internal sealed class InventoryWorker(InventoryStatusClient statusClient, AgentMetricSettingsRuntime settings, InventorySettingsRuntime inventorySettings,
    SamplingBudgetCoordinator budget, IConfiguration configuration, TimeProvider clock, ILogger<InventoryWorker> logger,
    IMetricResourceMonitor? resourceMonitor = null,
    Func<InventorySource, CancellationToken, Task<InventoryReadResult<InventoryEntry>>>? collectOverride = null, AgentModuleFailures? failures = null,
    AgentSettingsRuntime? features = null, ProcessSamples? samples = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        InventoryScanScheduler schedule = new(clock, Sources(), OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
            ? [InventorySource.HostProcesses, InventorySource.HostServices, InventorySource.HostListeners] : []);
        SourceFailures<InventorySource> unavailable = new();
        AgentSettingsOwner? active = null;
        IAsyncDisposable? ownership = null;
        using IMetricResourceMonitor resources = resourceMonitor ?? new MetricResourceMonitor();
        InventoryCollector collector = new(clock, failure => logger.LogWarning("Windows Update inventory failed. {Diagnostic}", failure));
        InventoryCycle cycle = new(statusClient, clock, samples is null ? null : samples.SetSupport);
        int networkRevision = 0;
        int queuedRevision = 0;
        void AddressChanged(object? sender, EventArgs args) => Interlocked.Increment(ref networkRevision);
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += AddressChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (features?.Current.IsEnabled(AgentFeatures.Inventory) == false)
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
                            ownership = null;
                            active = null;
                            ownership = owner is null ? null : vault.AcquireInventoryOwnership();
                            active = owner;
                            schedule.Reset();
                            unavailable.Clear();
                        }
                        InventorySettings? inventoryPolicy = owner is null ? null : inventorySettings.ApplyForOwner(owner, clock.GetUtcNow());
                        AgentMetricSettings? metricPolicy = owner is null ? null : settings.ForOwner(owner);
                        InventorySource? source = inventoryPolicy is not null && metricPolicy is not null
                            ? schedule.Next(inventoryPolicy.ScanIntervalSeconds, metricPolicy.ProcessIntervalSeconds) : null;
                        int revision = Volatile.Read(ref networkRevision);
                        if (source is null && inventoryPolicy is not null && metricPolicy is not null && revision != queuedRevision)
                            source = InventorySource.HostNetwork;
                        if (owner is not null && inventoryPolicy is not null && source is { } selectedSource)
                        {
                            InventoryCycleResult result = await cycle.RunAsync(vault, uri, selectedSource, CollectAsync, stoppingToken, owner, ContinueUnderBudget);
                            // Reconciling an earlier pending batch must not consume a new address-change notification.
                            if (result.Source == InventorySource.HostNetwork && result.Kind is InventoryCycleKind.Queued or InventoryCycleKind.QueuedFailure or InventoryCycleKind.TooLarge)
                                queuedRevision = revision;
                            if (result.Kind is InventoryCycleKind.QueuedFailure or InventoryCycleKind.TooLarge or InventoryCycleKind.Rejected)
                                unavailable.Add(result.Source);
                            if (result.Kind == InventoryCycleKind.QueuedFailure)
                            { failures?.Record(owner, AgentModule.Inventory); logger.LogWarning("Agent inventory source {Source} exceeded a collection or queue limit; a failed read was queued.", result.Source); }
                            if (result.Kind is InventoryCycleKind.Complete or InventoryCycleKind.Rejected or InventoryCycleKind.TooLarge or InventoryCycleKind.ServerUnsupported)
                            {
                                if (result.Kind is InventoryCycleKind.Rejected or InventoryCycleKind.TooLarge)
                                {
                                    failures?.Record(owner, AgentModule.Inventory);
                                    logger.LogWarning("Agent inventory source {Source} was rejected; it will be retried on the next pass.", result.Source);
                                }
                                schedule.FinishSource(result.Source);
                            }

                            async Task<InventoryReadResult<InventoryEntry>> CollectAsync(InventorySource source, CancellationToken token)
                            {
                                InventoryReadResult<InventoryEntry> result = await WithBudget(inner =>
                                {
                                    if (inventorySettings.ApplyForOwner(owner, clock.GetUtcNow()) is null) throw new InventoryDeferredException();
                                    if (collectOverride is not null) return collectOverride(source, inner);
                                    IReadOnlyDictionary<(int, long), ProcessUsage>? usage = source == InventorySource.HostProcesses &&
                                        features?.Current.IsEnabled(AgentFeatures.Metrics) != false && settings.ForOwner(owner) is { } current
                                        ? samples?.Read(owner, TimeSpan.FromSeconds(current.ProcessIntervalSeconds * 2)) : null;
                                    return collector.ReadAsync(source, inner, usage);
                                }, token, true);
                                if (result.Status is InventoryReadStatus.Error or InventoryReadStatus.PermissionDenied)
                                {
                                    unavailable.Add(source);
                                    failures?.Record(owner, AgentModule.Inventory);
                                }
                                else if (result.Status == InventoryReadStatus.Complete ||
                                    source == InventorySource.WindowsUpdate && result.Status == InventoryReadStatus.Partial && result.Items.Count > 0)
                                {
                                    if (unavailable.Recovered(source)) failures?.ReportSuccess(owner, AgentModule.Inventory);
                                }
                                return result;
                            }

                            async Task<Vigiloom.Agent.Core.Transport.EnqueueResult> ContinueUnderBudget(
                                Func<CancellationToken, Task<Vigiloom.Agent.Core.Transport.EnqueueResult>> action, CancellationToken token)
                                => await WithBudget(action, token, false);

                            async Task<T> WithBudget<T>(Func<CancellationToken, Task<T>> action, CancellationToken token, bool checkThreshold)
                            {
                                await using IAsyncDisposable lease = await budget.AcquireAsync(token);
                                AgentMetricSettings? policy = settings.ForOwner(owner);
                                if (policy is null || configuration["Vigiloom:Agent:StateDirectory"] != directory ||
                                    configuration["Vigiloom:Agent:Server"] != server) throw new InventoryDeferredException();
                                budget.Cpu.SetAllowance(TimeSpan.FromMilliseconds(policy.CpuMillisecondsPerMinute));
                                budget.Io.SetAllowance((ulong)policy.IoLimitMiBPerMinute * 1024 * 1024);
                                if (checkThreshold && (budget.Cpu.Delay() > TimeSpan.Zero || budget.Io.Delay() > TimeSpan.Zero ||
                                    SamplingMemoryBudget.IsExceeded(resources.ReadWorkingSetBytes(), (long)policy.WorkingSetLimitMiB * 1024 * 1024)))
                                    throw new InventoryDeferredException();
                                TimeSpan cpu = resources.ReadCpuTime();
                                Core.Metrics.ProcessIoSnapshot io = await resources.ReadIoAsync(token);
                                try { return await action(token); }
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
                    }
                    else if (active is not null)
                    {
                        if (ownership is not null) await ownership.DisposeAsync();
                        ownership = null;
                        active = null;
                        schedule.Reset();
                    }
                }
                catch (InventoryDeferredException) { }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                    UnauthorizedAccessException or CryptographicException or System.Data.Common.DbException or Win32Exception)
                { failures?.Record(active, AgentModule.Inventory, ex); logger.LogWarning("Agent inventory collection is unavailable: {ErrorType}.", ex.GetType().Name); }
                try { await Task.Delay(PollInterval, clock, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= AddressChanged;
            if (ownership is not null) await ownership.DisposeAsync();
        }
    }

    private static InventorySource[] Sources() => OperatingSystem.IsWindows()
        ? Environment.Is64BitOperatingSystem
            ? [InventorySource.HostSystem, InventorySource.HostNetwork, InventorySource.HostVolumes, InventorySource.WindowsSoftware32, InventorySource.WindowsSoftware64,
                InventorySource.WindowsAccounts, InventorySource.WindowsGroups, InventorySource.WindowsQuickFix, InventorySource.WindowsUpdate]
            : [InventorySource.HostSystem, InventorySource.HostNetwork, InventorySource.HostVolumes, InventorySource.WindowsSoftware32, InventorySource.WindowsAccounts,
                InventorySource.WindowsGroups, InventorySource.WindowsQuickFix, InventorySource.WindowsUpdate]
        : OperatingSystem.IsLinux()
            ? [InventorySource.HostSystem, InventorySource.HostNetwork, InventorySource.HostVolumes, InventorySource.LinuxDpkg, InventorySource.LinuxRpm,
                InventorySource.LinuxAccounts, InventorySource.LinuxGroups]
            : [InventorySource.HostSystem];

    private sealed class InventoryDeferredException : Exception;
}
