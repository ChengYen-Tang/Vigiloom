using System.Globalization;
using System.Runtime.Versioning;

namespace Vigiloom.Agent.Platforms.Linux.Metrics;

/// <summary>Linux block-device counters. Diskstats sectors are always 512 bytes.</summary>
public readonly record struct DiskCounters(ulong Reads, ulong ReadSectors, ulong ReadMilliseconds,
    ulong Writes, ulong WriteSectors, ulong WriteMilliseconds)
{
    public DiskRates? Since(DiskCounters previous, TimeSpan elapsed, TimeSpan maximumInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumInterval, TimeSpan.Zero);
        if (elapsed <= TimeSpan.Zero || elapsed > maximumInterval || Reads < previous.Reads ||
            ReadSectors < previous.ReadSectors || ReadMilliseconds < previous.ReadMilliseconds ||
            Writes < previous.Writes || WriteSectors < previous.WriteSectors || WriteMilliseconds < previous.WriteMilliseconds)
            return null;
        ulong reads = Reads - previous.Reads;
        ulong writes = Writes - previous.Writes;
        return new((ReadSectors - previous.ReadSectors) * 512d / elapsed.TotalSeconds,
            (WriteSectors - previous.WriteSectors) * 512d / elapsed.TotalSeconds,
            reads == 0 ? null : (double)(ReadMilliseconds - previous.ReadMilliseconds) / reads,
            writes == 0 ? null : (double)(WriteMilliseconds - previous.WriteMilliseconds) / writes);
    }
}

public readonly record struct DiskRates(double ReadBytesPerSecond, double WriteBytesPerSecond,
    double? ReadLatencyMilliseconds, double? WriteLatencyMilliseconds);
public sealed record DiskSnapshot(IReadOnlyDictionary<string, DiskCounters> Devices, bool Truncated);

public static class DiskReader
{
    public const int MaximumDevices = 256;
    public const int MaximumLines = 8192;

    [SupportedOSPlatform("linux")]
    public static async Task<DiskSnapshot?> ReadAsync(CancellationToken token)
    {
        using StreamReader reader = new("/proc/diskstats");
        List<string> lines = new();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (lines.Count == MaximumLines) return null;
            lines.Add(line);
        }
        return Parse(lines);
    }

    public static DiskSnapshot? Parse(IEnumerable<string> lines)
    {
        Dictionary<string, DiskCounters>? devices = new(StringComparer.Ordinal);
        Span<Range> fields = stackalloc Range[14];
        int count = 0;
        bool truncated = false;
        foreach (string? line in lines)
        {
            if (++count > MaximumLines) return null;
            ReadOnlySpan<char> text = line.AsSpan();
            if (text.SplitAny(fields, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries) < fields.Length ||
                !uint.TryParse(text[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out uint major) ||
                !uint.TryParse(text[fields[1]], NumberStyles.None, CultureInfo.InvariantCulture, out uint minor) ||
                !Number(text[fields[3]], out ulong reads) || !Number(text[fields[5]], out ulong readSectors) || !Number(text[fields[6]], out ulong readMs) ||
                !Number(text[fields[7]], out ulong writes) || !Number(text[fields[9]], out ulong writeSectors) || !Number(text[fields[10]], out ulong writeMs)) return null;
            ReadOnlySpan<char> name = text[fields[2]];
            if (name.Length > 220) return null;
            foreach (char character in name)
                if (char.IsControl(character)) return null;
            if (devices.Count == MaximumDevices) { truncated = true; continue; }
            string key = $"{major}:{minor}:{name}";
            if (!devices.TryAdd(key, new(reads, readSectors, readMs, writes, writeSectors, writeMs))) return null;
        }
        return new(devices, truncated);
    }

    private static bool Number(ReadOnlySpan<char> text, out ulong value) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
