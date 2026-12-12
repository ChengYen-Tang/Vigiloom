using System.ComponentModel;
using System.Diagnostics;

namespace Vigiloom.Agent.Core.Metrics;

public sealed record ProcessCounters(int Id, long StartedUtcTicks, TimeSpan CpuTime, long WorkingSetBytes);
public sealed record ProcessRate(ProcessCounters Counters, double? CpuPercent);
public sealed record ProcessSample(IReadOnlyList<ProcessRate> Processes, int UnavailableProcesses, bool Truncated, bool BudgetExhausted = false);

/// <summary>Samples at most 256 processes per pass; CPU percent is relative to one logical CPU.</summary>
public sealed class ProcessSampler(TimeProvider clock)
{
    public const int MaximumProcesses = 256;
    private readonly ProcessRateTracker tracker = new(clock);

    public void Reset() => tracker.Reset();

    public ProcessSample Sample(TimeSpan maximumInterval, CancellationToken token, TimeSpan? collectionBudget = null)
    {
        token.ThrowIfCancellationRequested();
        TimeSpan budget = collectionBudget ?? TimeSpan.FromSeconds(2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        long startedAt = clock.GetTimestamp();
        Process[] processes = Process.GetProcesses();
        try
        {
            Array.Sort(processes, static (a, b) => a.Id.CompareTo(b.Id));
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
                    // Clear the enumeration snapshot before reading and recheck the
                    // process instance after the individual OS property reads.
                    process.Refresh();
                    long started = process.StartTime.ToUniversalTime().Ticks;
                    TimeSpan cpu = process.TotalProcessorTime;
                    long workingSet = process.WorkingSet64;
                    // StartTime is cached independently of Refresh. A fresh object
                    // is required to detect PID reuse across the property reads.
                    Process verification;
                    try { verification = Process.GetProcessById(process.Id); }
                    catch (ArgumentException) { unavailable++; continue; }
                    using (verification)
                    {
                        long verifiedStart = verification.StartTime.ToUniversalTime().Ticks;
                        if (started <= 0 || started != verifiedStart || cpu < TimeSpan.Zero || workingSet < 0) { unavailable++; continue; }
                        samples.Add(new(process.Id, started, cpu, workingSet));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or UnauthorizedAccessException)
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
}

/// <summary>Only calculates CPU for the same PID and start time in consecutive samples.</summary>
public sealed class ProcessRateTracker(TimeProvider clock)
{
    private Dictionary<(int Id, long StartedUtcTicks), TimeSpan> previous = [];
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
        Dictionary<(int, long), TimeSpan>? next = new(current.Count);
        List<ProcessRate> result = new(current.Count);
        foreach (ProcessCounters? item in current)
        {
            (int Id, long StartedUtcTicks) key = (item.Id, item.StartedUtcTicks);
            if (!next.TryAdd(key, item.CpuTime)) throw new ArgumentException("Duplicate process identity.", nameof(current));
            double? percent = null;
            if (elapsed > TimeSpan.Zero && elapsed <= maximumInterval && previous.TryGetValue(key, out TimeSpan old) && item.CpuTime >= old)
                percent = (item.CpuTime - old).TotalSeconds / elapsed.TotalSeconds * 100;
            result.Add(new(item, percent));
        }
        previous = next;
        previousTimestamp = timestamp;
        return result;
    }
}
