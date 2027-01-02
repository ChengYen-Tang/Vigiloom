using System.Text.Json;

namespace Vigiloom.Agent.Hosting.Diagnostics;

/// <summary>Single writer. A reader may hold a previous segment open during rotation.</summary>
internal sealed class RollingJournal(string directory, int segmentBytes = 5_000_000)
{
    private const int Segments = 4;

    private string Segment(int index) => Path.Combine(directory, $"agent.{index}.jsonl");

    public void Append(DiagnosticEntry entry)
    {
        byte[] record = JsonSerializer.SerializeToUtf8Bytes(entry);
        if (record.Length >= segmentBytes) return;
        Directory.CreateDirectory(directory);
        DateTime today = entry.At.UtcDateTime.Date;
        // Do not mix UTC days in a segment. A quiet service still expires old segments.
        for (int index = Segments - 1; index >= 0; --index)
        {
            FileInfo file = new(Segment(index));
            if (!file.Exists) continue;
            if (file.LastWriteTimeUtc.Date < today.AddDays(-2)) file.Delete();
            else if (index == 0 && (file.LastWriteTimeUtc.Date != today ||
                file.Length + record.Length + 1 > segmentBytes || !EndsInNewline(file.FullName)))
            {
                for (int slot = Segments - 1; slot > 0; --slot)
                    if (File.Exists(Segment(slot - 1))) File.Move(Segment(slot - 1), Segment(slot), true);
            }
        }
        using FileStream stream = new(Segment(0), FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
        stream.Write(record);
        stream.WriteByte((byte)'\n');
    }

    private static bool EndsInNewline(string path)
    {
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length == 0) return true;
        file.Seek(-1, SeekOrigin.End);
        return file.ReadByte() == '\n';
    }
}
