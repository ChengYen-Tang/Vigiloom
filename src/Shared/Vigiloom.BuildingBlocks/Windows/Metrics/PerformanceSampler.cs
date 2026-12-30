using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Vigiloom.BuildingBlocks.Windows.Metrics;

public sealed record PerformanceSample(CpuCoreSample? Cpu, DiskSample? Disk)
{
    public const string PipeName = "Vigiloom.Updater.Performance.ReadOnly";
    public const int MaximumBytes = 1024 * 1024;
}

/// <summary>One pair of stateful, serial PDH queries. Each query resets independently on failure.</summary>
[SupportedOSPlatform("windows")]
public sealed class PerformanceSampler(TimeProvider clock) : IDisposable
{
    private readonly CpuCoreReader cpu = new(clock);
    private readonly DiskReader disk = new(clock);

    public static bool IsDomainController()
    {
        try
        {
            return string.Equals(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\ProductOptions",
                "ProductType", null) as string, "LanmanNT", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // If the role cannot be confirmed, only attempt direct, unprivileged collection.
            return false;
        }
    }

    public PerformanceSample Read(TimeSpan maximumInterval)
    {
        CpuCoreSample? cores;
        DiskSample? disks;
        try { cores = cpu.Read(maximumInterval); }
        catch (InvalidOperationException) { cores = null; }
        try { disks = disk.Read(maximumInterval); }
        catch (InvalidOperationException) { disks = null; }
        return new(cores, disks);
    }

    public void Dispose()
    {
        cpu.Dispose();
        disk.Dispose();
    }
}
