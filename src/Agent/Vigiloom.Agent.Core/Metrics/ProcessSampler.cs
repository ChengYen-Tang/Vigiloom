using System.ComponentModel;
using System.Diagnostics;
using Vigiloom.Agent.Core.Processes;

namespace Vigiloom.Agent.Core.Metrics;

public sealed record ProcessCounters(int Id, long StartedUtcTicks, TimeSpan CpuTime, long WorkingSetBytes, ProcessIoSnapshot? Disk = null);
public sealed record ProcessRate(ProcessCounters Counters, double? CpuPercent, double? DiskReadBytesPerSecond = null, double? DiskWriteBytesPerSecond = null);
public sealed record ProcessSample(IReadOnlyList<ProcessRate> Processes, int UnavailableProcesses, bool Truncated, bool BudgetExhausted = false);

/// <summary>Samples readable processes within the collection budget. CPU percent is relative to one logical CPU.</summary>
public static class ProcessSampler
{
    public const int MaximumProcesses = ProcessReader.MaximumProcesses;

    public static ProcessSample Sample(TimeProvider clock, ProcessRateTracker tracker, TimeSpan maximumInterval, CancellationToken token, TimeSpan budget)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        long startedAt = clock.GetTimestamp();
        Process[] processes = Process.GetProcesses();
        try
        {
            List<ProcessCounters> samples = new(Math.Min(processes.Length, MaximumProcesses));
            int unavailable = 0;
            bool exhausted = false;
            for (int i = 0; i < processes.Length && i < MaximumProcesses; i++)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan elapsed = clock.GetElapsedTime(startedAt, clock.GetTimestamp());
                if (elapsed < TimeSpan.Zero || elapsed >= budget) { exhausted = true; break; }
                try
                {
                    Process process = processes[i];
                    if (process.Id == 0) continue;
                    // Clear the enumeration snapshot before reading and recheck the
                    // process instance after the individual OS property reads.
                    process.Refresh();
                    long started = process.StartTime.ToUniversalTime().Ticks;
                    TimeSpan cpu = process.TotalProcessorTime;
                    long workingSet = process.WorkingSet64;
                    ProcessIoSnapshot? disk = OperatingSystem.IsLinux() ? LinuxProcessDisk.Read(process.Id) : null;
                    // StartTime is cached independently of Refresh. A fresh object
                    // is required to detect PID reuse across the property reads.
                    Process verification;
                    try { verification = Process.GetProcessById(process.Id); }
                    catch (ArgumentException) { continue; }
                    using (verification)
                    {
                        long verifiedStart = verification.StartTime.ToUniversalTime().Ticks;
                        if (started != verifiedStart) continue;
                        if (started <= 0 || cpu < TimeSpan.Zero || workingSet < 0) { unavailable++; continue; }
                        samples.Add(new(process.Id, started, cpu, workingSet, disk));
                    }
                }
                // A process can exit or be protected by the OS. Neither means the sampler failed.
                catch (Exception ex) when (IsSkippedProcess(ex)) { }
                catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
                {
                    unavailable++;
                }
            }
            return new(tracker.Update(samples, clock.GetTimestamp(), maximumInterval), unavailable, processes.Length > MaximumProcesses, exhausted);
        }
        finally
        {
            foreach (Process? process in processes) process.Dispose();
        }
    }

    internal static bool IsSkippedProcess(Exception error) =>
        error is InvalidOperationException or UnauthorizedAccessException ||
        error is Win32Exception native && (OperatingSystem.IsWindows()
            ? native.NativeErrorCode is 5 or 87
            : native.NativeErrorCode is 1 or 3 or 13);
}

/// <summary>Only calculates CPU for the same PID and start time in consecutive samples.</summary>
public sealed class ProcessRateTracker(TimeProvider clock)
{
    private Dictionary<(int Id, long StartedUtcTicks), ProcessCounters> previous = [];
    private long? previousTimestamp;

    public void Reset()
    {
        previous.Clear();
        previousTimestamp = null;
    }

    public IReadOnlyList<ProcessRate> Update(IReadOnlyList<ProcessCounters> current, long timestamp, TimeSpan maximumInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumInterval, TimeSpan.Zero);
        TimeSpan elapsed = previousTimestamp is { } prior ? clock.GetElapsedTime(prior, timestamp) : TimeSpan.Zero;
        Dictionary<(int, long), ProcessCounters> next = new(current.Count);
        List<ProcessRate> result = new(current.Count);
        foreach (ProcessCounters? item in current)
        {
            (int Id, long StartedUtcTicks) key = (item.Id, item.StartedUtcTicks);
            if (!next.TryAdd(key, item)) throw new ArgumentException("Duplicate process identity.", nameof(current));
            double? percent = null, read = null, write = null;
            if (elapsed > TimeSpan.Zero && elapsed <= maximumInterval && previous.TryGetValue(key, out ProcessCounters? old))
            {
                if (item.CpuTime >= old.CpuTime)
                    percent = (item.CpuTime - old.CpuTime).TotalSeconds / elapsed.TotalSeconds * 100;
                if (old.Disk is { } before && item.Disk is { } after)
                {
                    if (after.ReadBytes >= before.ReadBytes) read = (after.ReadBytes - before.ReadBytes) / elapsed.TotalSeconds;
                    if (after.WriteBytes >= before.WriteBytes) write = (after.WriteBytes - before.WriteBytes) / elapsed.TotalSeconds;
                }
            }
            result.Add(new(item, percent, read, write));
        }
        previous = next;
        previousTimestamp = timestamp;
        return result;
    }
}
