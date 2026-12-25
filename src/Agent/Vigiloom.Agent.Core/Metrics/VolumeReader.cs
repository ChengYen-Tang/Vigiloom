using Vigiloom.Contracts;

namespace Vigiloom.Agent.Core.Metrics;

/// <summary>Capacity available to the Agent's account on a local mounted volume, in bytes.</summary>
public sealed record VolumeCapacity(string Mount, long TotalBytes, long AvailableBytes);
public sealed record VolumeSample(IReadOnlyList<VolumeCapacity> Volumes, int UnavailableVolumes, bool Truncated);

public static class VolumeReader
{
    public const int MaximumVolumes = 256;

    /// <summary>Reads Windows local and removable volumes; this is not a physical-disk inventory.</summary>
    public static VolumeSample ReadWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        DriveInfo[] drives = DriveInfo.GetDrives();
        Array.Sort(drives, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        List<VolumeCapacity> values = new(Math.Min(drives.Length, MaximumVolumes));
        int unavailable = 0;
        int eligible = 0;
        foreach (DriveInfo? drive in drives)
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                eligible++;
                if (eligible > MaximumVolumes) continue;
                if (!drive.IsReady) { unavailable++; continue; }
                long total = drive.TotalSize;
                long available = drive.AvailableFreeSpace;
                if (total <= 0 || available < 0 || available > total || string.IsNullOrWhiteSpace(drive.Name) ||
                    drive.Name.Length > 256 || TextValidation.ContainsControl(drive.Name))
                {
                    unavailable++;
                    continue;
                }
                values.Add(new(drive.Name, total, available));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unavailable++;
            }
        }
        return new(values, unavailable, eligible > MaximumVolumes);
    }
}
