using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Updater.Core.Watchdog;

internal sealed partial class DiagnosticFiles(string stateDirectory)
{
    private readonly string agent = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(stateDirectory))!,
        OperatingSystem.IsWindows() ? "Agent" : "agent");

    public async Task<AgentPulse?> PulseAsync(CancellationToken token)
    {
        byte[]? bytes = await ReadAsync("pulse.json", 4096, false, token);
        if (bytes is null) return null;
        try
        {
            AgentPulse? pulse = JsonSerializer.Deserialize<AgentPulse>(bytes);
            return DiagnosticLimits.Valid(pulse) ? pulse : null;
        }
        catch (JsonException) { return null; }
    }

    public Task<JournalEvent[]> EventsAsync(DateTimeOffset from, DateTimeOffset through, CancellationToken token) =>
        ReadSegmentsAsync(from, through, i => ReadAsync($"agent.{i}.jsonl", 512 * 1024, true, token));

    internal static async Task<JournalEvent[]> ReadSegmentsAsync(DateTimeOffset from, DateTimeOffset through,
        Func<int, Task<byte[]?>> read)
    {
        List<JournalEvent> events = [];
        byte[]? newer = null;
        for (int i = 0; i < 4 && events.Count < DiagnosticLimits.MaxEvents / 2; ++i)
        {
            byte[]? bytes = await read(i);
            if (bytes is null) continue;
            // Rotation can move the segment just read to the next slot. It may have grown before the rename.
            int boundary = Overlap(bytes, newer);
            newer = bytes;
            int end = bytes.AsSpan().LastIndexOf((byte)'\n');
            while (end > boundary && events.Count < DiagnosticLimits.MaxEvents / 2)
            {
                int start = bytes.AsSpan(0, end).LastIndexOf((byte)'\n') + 1;
                if (end - start is > 0 and <= 16384 && bytes[start] == '{')
                {
                    try
                    {
                        JournalEvent? entry = JsonSerializer.Deserialize<JournalEvent>(bytes.AsSpan(start, end - start));
                        if (entry is not null && entry.At >= from && entry.At <= through && DiagnosticLimits.Valid(entry))
                            events.Add(entry);
                    }
                    catch (JsonException) { }
                }
                end = start - 1;
            }
        }
        events.Reverse();
        return [.. events];
    }

    private static int Overlap(ReadOnlySpan<byte> current, ReadOnlySpan<byte> newer)
    {
        int end = newer.LastIndexOf((byte)'\n');
        if (end <= 0) return 0;
        int start = newer[..end].LastIndexOf((byte)'\n') + 1;
        int match = current.LastIndexOf(newer[start..(end + 1)]);
        if (match < 0 || match > start) return 0;
        int overlap = match + end - start + 1;
        // The first line of a bounded tail may be incomplete.
        int skip = current[0] == 0 ? 1 : 0;
        return current[skip..overlap].SequenceEqual(newer[(start - match + skip)..(end + 1)]) ? overlap : 0;
    }

    private async Task<byte[]?> ReadAsync(string name, int limit, bool tail, CancellationToken token)
    {
        try
        {
            using SafeFileHandle handle = Open(name);
            if (handle.IsInvalid) return null;
            long length = RandomAccess.GetLength(handle);
            if (length <= 0 || length > (tail ? 5_000_000 : limit)) return null;
            byte[] bytes = new byte[Math.Min(limit, length)];
            long offset = length - bytes.Length;
            for (int read = 0; read < bytes.Length;)
            {
                int count = await RandomAccess.ReadAsync(handle, bytes.AsMemory(read), offset + read, token);
                if (count == 0) return null;
                read += count;
            }
            if (offset > 0) bytes[0] = 0; // Ignore a possibly partial first line.
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private SafeFileHandle Open(string name)
    {
        if (OperatingSystem.IsLinux())
        {
            // The writer runs with lower privileges. Pin each directory and never follow links or block on a FIFO.
            const int flags = 0x80000 | 0x20000 | 0x800; // CLOEXEC, NOFOLLOW, NONBLOCK
            const int directory = 0x10000;
            using SafeFileHandle parent = new(OpenAt(-100, agent, flags | directory), true);
            using SafeFileHandle child = new(OpenAt(parent.DangerousGetHandle().ToInt32(), "diagnostics", flags | directory), true);
            SafeFileHandle result = new(OpenAt(child.DangerousGetHandle().ToInt32(), name, flags), true);
            GC.KeepAlive(child);
            return result;
        }
        string path = Path.Combine(agent, "diagnostics");
        string file = Path.Combine(path, name);
        if (((File.GetAttributes(agent) | File.GetAttributes(path) | File.GetAttributes(file)) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected diagnostic link.");
        return File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
    }

    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAt(int directory, string path, int flags);
}
