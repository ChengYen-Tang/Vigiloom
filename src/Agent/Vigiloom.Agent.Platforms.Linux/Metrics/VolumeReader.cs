using System.Runtime.Versioning;
using System.Text;
using Vigiloom.Agent.Core.Metrics;

namespace Vigiloom.Agent.Platforms.Linux.Metrics;

/// <summary>Finds known local Linux mount types before requesting capacity.</summary>
public static class VolumeReader
{
    public const int MaximumMountLines = 8192;
    private static readonly HashSet<string> LocalTypes =
    [
        with(StringComparer.Ordinal),
        "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "vfat", "exfat", "ntfs3", "overlay", "overlayfs", "squashfs"
    ];

    [SupportedOSPlatform("linux")]
    public static async Task<VolumeSample> ReadAsync(CancellationToken token)
    {
        using StreamReader reader = new("/proc/self/mountinfo");
        List<string> lines = new();
        bool limited = false;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (lines.Count == MaximumMountLines) { limited = true; break; }
            lines.Add(line);
        }
        MountCandidates candidates = ParseMounts(lines);
        // Incomplete or malformed metadata might omit a covering remote mount.
        if (limited || candidates.Malformed) return new([], candidates.InvalidMounts, limited || candidates.Truncated);
        List<VolumeCapacity> volumes = new(candidates.Mounts.Count);
        int unavailable = candidates.InvalidMounts;
        foreach (string? mount in candidates.Mounts)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                DriveInfo drive = new(mount);
                long total = drive.TotalSize;
                long available = drive.AvailableFreeSpace;
                if (total <= 0 || available < 0 || available > total) { unavailable++; continue; }
                volumes.Add(new(mount, total, available));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                unavailable++;
            }
        }
        return new(volumes, unavailable, limited || candidates.Truncated);
    }

    /// <summary>Parses mount metadata only; remote and unrecognized types are not probed.</summary>
    public static MountCandidates ParseMounts(IEnumerable<string> lines)
    {
        List<string> mounts = new();
        HashSet<string>? seen = new(StringComparer.Ordinal);
        HashSet<string> unknownOrRemote = new(StringComparer.Ordinal);
        List<string> local = new();
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> localTypes = LocalTypes.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<Range> fields = stackalloc Range[6];
        int invalid = 0;
        bool malformed = false;
        bool truncated = false;
        foreach (string? line in lines)
        {
            int separator = line.IndexOf(" - ", StringComparison.Ordinal);
            if (separator < 0) { invalid++; malformed = true; continue; }
            ReadOnlySpan<char> right = line.AsSpan(separator + 3);
            int end = right.IndexOf(' ');
            if (end < 0) { invalid++; malformed = true; continue; }
            ReadOnlySpan<char> left = line.AsSpan(0, separator);
            if (left.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries) < fields.Length ||
                !TryDecodeMount(left[fields[4]], out string mount)) { invalid++; malformed = true; continue; }
            ReadOnlySpan<char> type = right[..end];
            if (!localTypes.Contains(type)) unknownOrRemote.Add(mount);
            else if (!IsWslSystemMount(mount, type, left[fields[5]])) local.Add(mount);
        }
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> remoteMounts = unknownOrRemote.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (string? mount in local)
        {
            // An unknown or remote mount can hide an older local mount at the same
            // path or below it. Do not probe paths whose visible backing is unclear.
            if (IsCovered(mount, remoteMounts)) { invalid++; continue; }
            if (!seen.Add(mount)) continue;
            if (mounts.Count == Vigiloom.Agent.Core.Metrics.VolumeReader.MaximumVolumes) { truncated = true; continue; }
            mounts.Add(mount);
        }
        return new(mounts, invalid, truncated, malformed);
    }

    // WSL exposes kernel images and WSLg aliases as mounts, not independent storage.
    private static bool IsWslSystemMount(string mount, ReadOnlySpan<char> type, ReadOnlySpan<char> options) =>
        type switch
        {
            "overlay" or "overlayfs" => mount is "/mnt/wslg/doc" or "/mnt/wslg/versions.txt" or "/usr/lib/wsl/lib"
                || (mount.StartsWith("/usr/lib/modules/", StringComparison.Ordinal) && mount.EndsWith("-WSL2", StringComparison.OrdinalIgnoreCase)),
            "ext4" => options.StartsWith("ro", StringComparison.Ordinal) && (mount == "/mnt/wslg/distro"
                || (mount.StartsWith("/usr/src/linux-headers-", StringComparison.Ordinal) && mount.EndsWith("-WSL2", StringComparison.OrdinalIgnoreCase))),
            _ => false
        };

    private static bool IsCovered(ReadOnlySpan<char> mount, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> unknownOrRemote)
    {
        ReadOnlySpan<char> current = mount;
        while (true)
        {
            if (unknownOrRemote.Contains(current)) return true;
            if (current.SequenceEqual("/")) return false;
            int slash = current.LastIndexOf('/');
            current = slash <= 0 ? "/" : current[..slash];
        }
    }

    private static bool TryDecodeMount(ReadOnlySpan<char> encoded, out string mount)
    {
        StringBuilder? builder = null;
        for (int i = 0; i < encoded.Length; i++)
        {
            char c = encoded[i];
            if (c == '\\')
            {
                if (i + 3 >= encoded.Length) { mount = ""; return false; }
                ReadOnlySpan<char> escape = encoded.Slice(i + 1, 3);
                if (escape.SequenceEqual("040")) c = ' ';
                else if (escape.SequenceEqual("134")) c = '\\';
                else { mount = ""; return false; }
                builder ??= new StringBuilder(encoded.Length).Append(encoded[..i]);
                i += 3;
            }
            if (char.IsControl(c)) { mount = ""; return false; }
            builder?.Append(c);
        }
        mount = builder?.ToString() ?? encoded.ToString();
        return mount.StartsWith('/') && mount.Length <= 256;
    }
}

public sealed record MountCandidates(IReadOnlyList<string> Mounts, int InvalidMounts, bool Truncated, bool Malformed);
