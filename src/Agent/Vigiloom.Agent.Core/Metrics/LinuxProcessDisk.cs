using System.Buffers.Text;

namespace Vigiloom.Agent.Core.Metrics;

internal static class LinuxProcessDisk
{
    // rchar/wchar count syscall bytes, including non-storage I/O. Use storage counters only.
    internal static ProcessIoSnapshot? Read(int pid)
    {
        try
        {
            using FileStream stream = new($"/proc/{pid}/io", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            Span<byte> buffer = stackalloc byte[512];
            int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return length < buffer.Length ? Parse(buffer[..length]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static ProcessIoSnapshot? Parse(ReadOnlySpan<byte> text)
    {
        ulong? read = null, write = null;
        foreach (Range range in text.Split((byte)'\n'))
        {
            ReadOnlySpan<byte> line = text[range];
            bool isRead = line.StartsWith("read_bytes: "u8);
            if (!isRead && !line.StartsWith("write_bytes: "u8)) continue;
            ReadOnlySpan<byte> number = line[(isRead ? "read_bytes: "u8.Length : "write_bytes: "u8.Length)..];
            if (!Utf8Parser.TryParse(number, out ulong value, out int consumed) || consumed != number.Length) return null;
            if (isRead) read = value;
            else write = value;
        }
        return read is { } r && write is { } w ? new(r, w) : null;
    }
}
