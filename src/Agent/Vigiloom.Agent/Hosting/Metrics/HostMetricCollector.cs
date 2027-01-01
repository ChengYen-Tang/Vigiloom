using System.ComponentModel;
using System.Net.NetworkInformation;
using Vigiloom.Agent.Core.Metrics;
using Vigiloom.Agent.Core.Updates;
using Vigiloom.BuildingBlocks.Windows.Metrics;
using Vigiloom.Contracts;
using Vigiloom.Contracts.Agent;
using LinuxCpuReader = Vigiloom.Agent.Platforms.Linux.Metrics.CpuReader;
using LinuxCpuTicks = Vigiloom.Agent.Platforms.Linux.Metrics.CpuTicks;
using LinuxMemoryReader = Vigiloom.Agent.Platforms.Linux.Metrics.MemoryReader;
using LinuxLoadReader = Vigiloom.Agent.Platforms.Linux.Metrics.LoadReader;
using LinuxDiskReader = Vigiloom.Agent.Platforms.Linux.Metrics.DiskReader;
using LinuxDiskCounters = Vigiloom.Agent.Platforms.Linux.Metrics.DiskCounters;
using LinuxVolumeReader = Vigiloom.Agent.Platforms.Linux.Metrics.VolumeReader;
using WindowsMemoryReader = Vigiloom.Agent.Platforms.Windows.Metrics.MemoryReader;
using WindowsProcessSampler = Vigiloom.Agent.Platforms.Windows.Metrics.WindowsProcessSampler;
using WindowsPageFileReader = Vigiloom.Agent.Platforms.Windows.Metrics.PageFileReader;
using WindowsCpuReader = Vigiloom.Agent.Platforms.Windows.Metrics.CpuReader;
using WindowsCpuTicks = Vigiloom.Agent.Platforms.Windows.Metrics.CpuTicks;

namespace Vigiloom.Agent.Hosting.Metrics;

/// <summary>One collection result. Failed or unsupported sources never manufacture zero readings.</summary>
internal sealed record HostMetricCollection(IReadOnlyList<AgentMetricPoint> Points, IReadOnlyList<string> UnavailableSources,
    IReadOnlyDictionary<string, string>? FailureSources = null);

internal interface IHostMetricCollector : IDisposable
{
    Task<HostMetricCollection> CollectAsync(TimeSpan maximumInterval, CancellationToken token, bool includeProcesses = true);
    HostMetricCollection CollectProcesses(TimeSpan maximumInterval, CancellationToken token, TimeSpan? collectionBudget = null);
}

/// <summary>Collects host metrics without sharing counter state across Agent instances.</summary>
internal sealed class HostMetricCollector(TimeProvider clock,
    Func<DateTimeOffset, IReadOnlyList<ProcessRate>, bool>? captureSnapshot = null,
    Func<bool>? inventoryEnabled = null) : IHostMetricCollector
{
    private readonly NetworkSampler network = new(clock);
    private readonly ProcessRateTracker processes = new(clock);
    private IReadOnlyDictionary<string, LinuxCpuTicks>? previousCpu;
    private long previousCpuTimestamp;
    private WindowsCpuTicks? previousWindowsCpu;
    private long previousWindowsCpuTimestamp;
    private readonly bool useUpdaterCounters = OperatingSystem.IsWindows() && PerformanceSampler.IsDomainController();
    private PerformanceSampler? windowsCounters;
    private IReadOnlyDictionary<string, LinuxDiskCounters>? previousDisks;
    private long previousDiskTimestamp;

    public async Task<HostMetricCollection> CollectAsync(TimeSpan maximumInterval, CancellationToken token, bool includeProcesses = true)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumInterval, TimeSpan.Zero);
        List<AgentMetricPoint>? points = new();
        List<string>? unavailable = new();
        Dictionary<string, string>? failureSources = new(StringComparer.Ordinal);
        // A successful first counter read establishes a baseline, but cannot produce a rate.
        bool cpuBaseline = false;
        if (OperatingSystem.IsLinux())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                IReadOnlyDictionary<string, LinuxCpuTicks>? cpus = await LinuxCpuReader.ReadAsync(token);
                DateTimeOffset now = clock.GetUtcNow();
                long timestamp = clock.GetTimestamp();
                if (cpus is null) { previousCpu = null; unavailable.Add("cpu"); }
                else
                {
                    cpuBaseline = previousCpu is null;
                    if (previousCpu is not null)
                    {
                        TimeSpan elapsed = clock.GetElapsedTime(previousCpuTimestamp, timestamp);
                        foreach ((string name, LinuxCpuTicks current) in cpus)
                        {
                            if (!previousCpu.TryGetValue(name, out LinuxCpuTicks old)) continue;
                            double? value = current.PercentSince(old, elapsed, maximumInterval);
                            if (value is { } percent)
                                Add(points, now, name == "cpu" ? AgentMetricKind.CpuTotalPercent : AgentMetricKind.CpuCorePercent,
                                    "linux.proc.stat", name == "cpu" ? null : name[3..], percent);
                        }
                    }
                    previousCpu = cpus;
                    previousCpuTimestamp = timestamp;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                previousCpu = null;
                MarkFailure(unavailable, failureSources, "cpu", ex);
            }
            try
            {
                Platforms.Linux.Metrics.MemorySnapshot? memory = await LinuxMemoryReader.ReadAsync(token);
                DateTimeOffset now = clock.GetUtcNow();
                if (memory is { } result)
                {
                    Add(points, now, AgentMetricKind.MemoryTotalBytes, "linux.proc.meminfo", null, result.TotalBytes);
                    Add(points, now, AgentMetricKind.MemoryAvailableBytes, "linux.proc.meminfo", null, result.AvailableBytes);
                    if (result.SwapTotalBytes is { } total) Add(points, now, AgentMetricKind.SwapTotalBytes, "linux.proc.meminfo", null, total);
                    if (result.SwapFreeBytes is { } free) Add(points, now, AgentMetricKind.SwapFreeBytes, "linux.proc.meminfo", null, free);
                }
                else unavailable.Add("memory");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MarkFailure(unavailable, failureSources, "memory", ex); }
            token.ThrowIfCancellationRequested();
            try
            {
                Platforms.Linux.Metrics.LoadAverages? load = await LinuxLoadReader.ReadAsync(token);
                DateTimeOffset now = clock.GetUtcNow();
                if (load is { } averages)
                {
                    Add(points, now, AgentMetricKind.LoadAverage1, "linux.proc.loadavg", null, averages.OneMinute);
                    Add(points, now, AgentMetricKind.LoadAverage5, "linux.proc.loadavg", null, averages.FiveMinutes);
                    Add(points, now, AgentMetricKind.LoadAverage15, "linux.proc.loadavg", null, averages.FifteenMinutes);
                }
                else unavailable.Add("load");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MarkFailure(unavailable, failureSources, "load", ex); }
            token.ThrowIfCancellationRequested();
            try
            {
                Platforms.Linux.Metrics.DiskSnapshot? disks = await LinuxDiskReader.ReadAsync(token);
                long timestamp = clock.GetTimestamp();
                if (disks is null)
                {
                    previousDisks = null;
                    unavailable.Add("disk_io");
                }
                else
                {
                    if (disks.Truncated) unavailable.Add("disk_io");
                    if (previousDisks is not null)
                    {
                        TimeSpan elapsed = clock.GetElapsedTime(previousDiskTimestamp, timestamp);
                        foreach ((string name, LinuxDiskCounters current) in disks.Devices)
                        {
                            if (!previousDisks.TryGetValue(name, out LinuxDiskCounters old) || current.Since(old, elapsed, maximumInterval) is not { } rates)
                            {
                                if (!unavailable.Contains("disk_io")) unavailable.Add("disk_io");
                                continue;
                            }
                            DateTimeOffset observedAt = clock.GetUtcNow();
                            Add(points, observedAt, AgentMetricKind.DiskReadBytesPerSecond, "linux.proc.diskstats", name, rates.ReadBytesPerSecond);
                            Add(points, observedAt, AgentMetricKind.DiskWriteBytesPerSecond, "linux.proc.diskstats", name, rates.WriteBytesPerSecond);
                            if (rates.ReadLatencyMilliseconds is { } readLatency)
                                Add(points, observedAt, AgentMetricKind.DiskReadLatencyMilliseconds, "linux.proc.diskstats", name, readLatency);
                            if (rates.WriteLatencyMilliseconds is { } writeLatency)
                                Add(points, observedAt, AgentMetricKind.DiskWriteLatencyMilliseconds, "linux.proc.diskstats", name, writeLatency);
                        }
                    }
                    if (disks.Devices.Count == 0 && !unavailable.Contains("disk_io")) unavailable.Add("disk_io");
                    previousDisks = disks.Devices;
                    previousDiskTimestamp = timestamp;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                previousDisks = null;
                MarkFailure(unavailable, failureSources, "disk_io", ex);
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            PerformanceSample? counters = useUpdaterCounters
                ? await WindowsUpdaterClient.ReadPerformanceAsync(maximumInterval, token)
                : null;
            counters ??= (windowsCounters ??= new PerformanceSampler(clock)).Read(maximumInterval);
            AddWindowsCounters(counters, clock.GetUtcNow(), points, unavailable, failureSources);
            try
            {
                WindowsCpuTicks? cpu = WindowsCpuReader.Read();
                cpuBaseline = cpu is not null && previousWindowsCpu is null;
                DateTimeOffset now = clock.GetUtcNow();
                long timestamp = clock.GetTimestamp();
                if (!points.Any(x => x.Kind == AgentMetricKind.CpuTotalPercent) && cpu is { } current && previousWindowsCpu is { } old &&
                    current.PercentSince(old, clock.GetElapsedTime(previousWindowsCpuTimestamp, timestamp), maximumInterval) is { } percent)
                    Add(points, now, AgentMetricKind.CpuTotalPercent, "windows.system-times", null, percent);
                previousWindowsCpu = cpu;
                previousWindowsCpuTimestamp = timestamp;
            }
            catch (Win32Exception) { previousWindowsCpu = null; }
            token.ThrowIfCancellationRequested();
            try
            {
                Platforms.Windows.Metrics.MemorySnapshot memory = WindowsMemoryReader.Read();
                DateTimeOffset now = clock.GetUtcNow();
                Add(points, now, AgentMetricKind.MemoryTotalBytes, "windows.memory", null, memory.TotalBytes);
                Add(points, now, AgentMetricKind.MemoryAvailableBytes, "windows.memory", null, memory.AvailableBytes);
            }
            catch (Win32Exception ex) { MarkFailure(unavailable, failureSources, "memory", ex); }
            try
            {
                Platforms.Windows.Metrics.PageFileSnapshot pageFile = WindowsPageFileReader.Read();
                DateTimeOffset now = clock.GetUtcNow();
                Add(points, now, AgentMetricKind.PageFileTotalBytes, "windows.pagefile", null, pageFile.TotalBytes);
                Add(points, now, AgentMetricKind.PageFileUsedBytes, "windows.pagefile", null, pageFile.UsedBytes);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidDataException) { MarkFailure(unavailable, failureSources, "pagefile", ex); }
        }
        else { unavailable.Add("cpu"); unavailable.Add("memory"); failureSources["cpu"] = failureSources["memory"] = AgentMetricUnavailableSource.Unsupported; }

        if (!cpuBaseline && !points.Any(x => x.Kind == AgentMetricKind.CpuTotalPercent) && !unavailable.Contains("cpu")) unavailable.Add("cpu");

        token.ThrowIfCancellationRequested();
        try
        {
            NetworkSample snapshot = network.Sample(maximumInterval);
            DateTimeOffset now = clock.GetUtcNow();
            if (snapshot.Incomplete) unavailable.Add("network");
            foreach (NetworkRate? item in snapshot.Interfaces)
            {
                if (string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 256 || TextValidation.ContainsControl(item.Id))
                {
                    if (!unavailable.Contains("network")) unavailable.Add("network");
                    continue;
                }
                AddOptional(points, now, AgentMetricKind.NetworkReceivedBytesPerSecond, item.Id, item.ReceivedBytesPerSecond);
                AddOptional(points, now, AgentMetricKind.NetworkSentBytesPerSecond, item.Id, item.SentBytesPerSecond);
                AddOptional(points, now, AgentMetricKind.NetworkReceivedErrorsPerSecond, item.Id, item.ReceivedErrorsPerSecond);
                AddOptional(points, now, AgentMetricKind.NetworkSentErrorsPerSecond, item.Id, item.SentErrorsPerSecond);
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            network.Reset();
            MarkFailure(unavailable, failureSources, "network", ex);
        }
        token.ThrowIfCancellationRequested();
        try
        {
            VolumeSample volumes = OperatingSystem.IsLinux() ? await LinuxVolumeReader.ReadAsync(token) : VolumeReader.ReadWindows();
            DateTimeOffset now = clock.GetUtcNow();
            if (volumes.Truncated || volumes.UnavailableVolumes > 0 || volumes.Volumes.Count == 0) unavailable.Add("volume");
            foreach (VolumeCapacity? volume in volumes.Volumes)
            {
                Add(points, now, AgentMetricKind.VolumeTotalBytes, "system.volume", volume.Mount, volume.TotalBytes);
                Add(points, now, AgentMetricKind.VolumeAvailableBytes, "system.volume", volume.Mount, volume.AvailableBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            MarkFailure(unavailable, failureSources, "volume", ex);
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) { unavailable.Add("disk_io"); failureSources["disk_io"] = AgentMetricUnavailableSource.Unsupported; }
        if (includeProcesses)
            CollectProcesses(points, unavailable, failureSources, maximumInterval, token);
        token.ThrowIfCancellationRequested();
        return new(points, unavailable, failureSources);
    }

    public HostMetricCollection CollectProcesses(TimeSpan maximumInterval, CancellationToken token, TimeSpan? collectionBudget = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumInterval, TimeSpan.Zero);
        List<AgentMetricPoint> points = new();
        List<string> unavailable = new();
        Dictionary<string, string> failureSources = new(StringComparer.Ordinal);
        CollectProcesses(points, unavailable, failureSources, maximumInterval, token, collectionBudget);
        return new(points, unavailable, failureSources);
    }

    private void CollectProcesses(List<AgentMetricPoint> points, List<string> unavailable, Dictionary<string, string> failureSources, TimeSpan maximumInterval, CancellationToken token, TimeSpan? collectionBudget = null)
    {
        if (inventoryEnabled?.Invoke() == false)
        {
            processes.Reset();
            captureSnapshot?.Invoke(clock.GetUtcNow(), []);
            return;
        }
        try
        {
            TimeSpan budget = collectionBudget ?? TimeSpan.FromSeconds(2);
            ProcessSample sample = OperatingSystem.IsWindows()
                ? WindowsProcessSampler.Sample(clock, processes, maximumInterval, token, budget)
                : ProcessSampler.Sample(clock, processes, maximumInterval, token, budget);
            if (sample.BudgetExhausted) unavailable.Add("process_budget");
            if (sample.Truncated || sample.UnavailableProcesses > 0 || sample.Processes.Count == 0 && !sample.BudgetExhausted) unavailable.Add("process");
            DateTimeOffset observedAt = clock.GetUtcNow();
            // New platforms receive these values once in the inventory snapshot, not in metric history.
            if (captureSnapshot?.Invoke(observedAt, sample.Processes) == true) return;
            foreach (ProcessRate? item in sample.Processes)
            {
                string dimension = $"{item.Counters.Id}:{item.Counters.StartedUtcTicks}";
                Add(points, observedAt, AgentMetricKind.ProcessWorkingSetBytes, "system.process", dimension, item.Counters.WorkingSetBytes);
                if (item.CpuPercent is { } percent)
                    Add(points, observedAt, AgentMetricKind.ProcessCpuPercent, "system.process", dimension, percent);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            processes.Reset();
            captureSnapshot?.Invoke(clock.GetUtcNow(), []);
            MarkFailure(unavailable, failureSources, "process", ex);
        }
    }

    internal static void AddWindowsCounters(PerformanceSample counters, DateTimeOffset now, List<AgentMetricPoint> points,
        List<string> unavailable, Dictionary<string, string> failures)
    {
        if (counters.Cpu is not { Incomplete: false }) unavailable.Add("cpu_cores");
        if (counters.Cpu is { } cpu)
        {
            foreach ((string name, double value) in cpu.Cores)
                Add(points, now, AgentMetricKind.CpuCorePercent, "windows.pdh.processor-information", name, value);
            if (cpu.Total is { } total)
                Add(points, now, AgentMetricKind.CpuTotalPercent, "windows.pdh.processor-information", null, total);
        }
        else failures["cpu_cores"] = AgentMetricUnavailableSource.Error;

        if (counters.Disk is not { Incomplete: false }) unavailable.Add("disk_io");
        if (counters.Disk is not { } sample)
        {
            failures["disk_io"] = AgentMetricUnavailableSource.Error;
            return;
        }
        foreach (DiskReading disk in sample.Disks)
        {
            if (disk.ReadBytesPerSecond is { } read) Add(points, now, AgentMetricKind.DiskReadBytesPerSecond, "windows.pdh.physicaldisk", disk.Instance, read);
            if (disk.WriteBytesPerSecond is { } write) Add(points, now, AgentMetricKind.DiskWriteBytesPerSecond, "windows.pdh.physicaldisk", disk.Instance, write);
            if (disk.ReadLatencyMilliseconds is { } readLatency) Add(points, now, AgentMetricKind.DiskReadLatencyMilliseconds, "windows.pdh.physicaldisk", disk.Instance, readLatency);
            if (disk.WriteLatencyMilliseconds is { } writeLatency) Add(points, now, AgentMetricKind.DiskWriteLatencyMilliseconds, "windows.pdh.physicaldisk", disk.Instance, writeLatency);
        }
    }

    internal static void MarkFailure(List<string> unavailable, Dictionary<string, string> failures, string source, Exception error)
    {
        unavailable.Add(source);
        failures[source] = error switch
        {
            UnauthorizedAccessException => AgentMetricUnavailableSource.PermissionDenied,
            Win32Exception { NativeErrorCode: 5 } when OperatingSystem.IsWindows() => AgentMetricUnavailableSource.PermissionDenied,
            Win32Exception { NativeErrorCode: 1 or 13 } when OperatingSystem.IsLinux() => AgentMetricUnavailableSource.PermissionDenied,
            PlatformNotSupportedException => AgentMetricUnavailableSource.Unsupported,
            _ => AgentMetricUnavailableSource.Error
        };
    }

    private static void AddOptional(List<AgentMetricPoint> points, DateTimeOffset at, AgentMetricKind kind, string dimension, double? value)
    {
        if (value is { } number) Add(points, at, kind, "system.network", dimension, number);
    }

    private static void Add(List<AgentMetricPoint> points, DateTimeOffset at, AgentMetricKind kind, string source, string? dimension, double value) =>
        points.Add(new(Guid.CreateVersion7(), at, kind, source, dimension, value));

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) windowsCounters?.Dispose();
    }
}
