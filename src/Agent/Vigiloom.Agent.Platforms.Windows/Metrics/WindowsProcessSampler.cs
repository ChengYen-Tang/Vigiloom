using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Metrics;
using Vigiloom.Agent.Platforms.Windows.Processes;

namespace Vigiloom.Agent.Platforms.Windows.Metrics;

[SupportedOSPlatform("windows")]
public static class WindowsProcessSampler
{
    // Read one snapshot without opening handles to processes owned by other accounts.
    public static ProcessSample Sample(TimeProvider clock, ProcessRateTracker tracker, TimeSpan maximumInterval,
        CancellationToken token, TimeSpan budget)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        long start = clock.GetTimestamp();
        List<ProcessCounters> counters = [];
        int unavailable = 0;
        bool truncated = false;
        bool exhausted = false;
        try
        {
            System.Management.EnumerationOptions options = new() { ReturnImmediately = true, Rewindable = false, Timeout = budget };
            using ManagementObjectSearcher searcher = new(new ManagementScope(@"root\cimv2"),
                new ObjectQuery("SELECT ProcessId, CreationDate, KernelModeTime, UserModeTime, WorkingSetSize FROM Win32_Process"), options);
            using ManagementObjectCollection rows = searcher.Get();
            using ManagementObjectCollection.ManagementObjectEnumerator iterator = rows.GetEnumerator();
            while (iterator.MoveNext())
            {
                using ManagementObject row = (ManagementObject)iterator.Current;
                token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(start) >= budget) { exhausted = true; break; }
                if (counters.Count == ProcessSampler.MaximumProcesses) { truncated = true; break; }
                if (row["ProcessId"] is not uint id || id is 0 or > int.MaxValue) continue;
                if (row["CreationDate"] is not string raw || !WindowsProcessReader.TryParseCreation(raw, out long created) ||
                    row["KernelModeTime"] is not ulong kernel || row["UserModeTime"] is not ulong user ||
                    kernel > long.MaxValue || user > long.MaxValue - kernel ||
                    row["WorkingSetSize"] is not ulong bytes || bytes > long.MaxValue)
                {
                    unavailable++;
                    continue;
                }
                counters.Add(new((int)id, created * 10, TimeSpan.FromTicks((long)(kernel + user)), (long)bytes));
            }
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied)
        {
            throw new UnauthorizedAccessException("Process counters are unavailable.", ex);
        }
        catch (Exception ex) when (ex is ManagementException or COMException)
        {
            throw new IOException("Could not read Windows process counters.", ex);
        }
        return new(tracker.Update(counters, clock.GetTimestamp(), maximumInterval), unavailable, truncated, exhausted);
    }
}
