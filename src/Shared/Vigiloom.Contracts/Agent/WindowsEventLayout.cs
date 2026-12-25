using System.Text;

namespace Vigiloom.Contracts.Agent;

/// <summary>Preserve the original XML spelling, including entity references and attribute quotes.</summary>
public readonly record struct WindowsEventLayout(string Pattern, string Values)
{
    // This character cannot occur in a Windows XML 1.0 event.
    public const char Separator = '\u001f';

    public static bool TrySplit(string xml, out WindowsEventLayout result)
    {
        result = default;
        if (!xml.StartsWith("<Event ", StringComparison.Ordinal) || !xml.EndsWith("</Event>", StringComparison.Ordinal)
            || xml.Contains(Separator) || xml.Contains("<!") || xml.Contains("<?")) return false;

        StringBuilder pattern = new(Math.Min(xml.Length, 2048));
        StringBuilder values = new(Math.Min(xml.Length / 4, 512));
        int start = 0;
        int count = 0;
        for (int i = 0; i < xml.Length; i++)
        {
            char marker = xml[i];
            if (marker is not ('>' or '"' or '\'')) continue;
            int valueStart = i + 1;
            int end = xml.IndexOf(marker == '>' ? '<' : marker, valueStart);
            if (end < 0) return marker == '>' && valueStart == xml.Length && Finish(out result);
            // Keep the provider's field definitions, but never put event text or a computer name in a shared layout.
            if ((marker != '>' && xml.AsSpan(0, i).EndsWith("<Data Name=", StringComparison.Ordinal)) ||
                (marker == '>' && end == valueStart))
            {
                i = end;
                continue;
            }
            if (count++ > 0) values.Append(Separator);
            values.Append(xml, valueStart, end - valueStart);
            pattern.Append(xml, start, valueStart - start).Append(Separator);
            start = i = end;
        }
        return false;

        bool Finish(out WindowsEventLayout layout)
        {
            layout = default;
            if (count == 0 || values.Length >= xml.Length) return false;
            layout = new(pattern.Append(xml, start, xml.Length - start).ToString(), values.ToString());
            return true;
        }
    }

    public static string Expand(string pattern, string values)
    {
        int maximum = AgentLogBatchCodec.MaximumContentCharacters;
        if (pattern.Length > maximum || values.Length > maximum) throw new InvalidDataException("Invalid event size.");
        int slots = pattern.AsSpan().Count(Separator);
        int delimiters = values.AsSpan().Count(Separator);
        if (delimiters >= slots) throw new InvalidDataException("Unexpected event field.");
        int length = pattern.Length - slots + values.Length - delimiters;
        if (slots != delimiters + 1 || length > maximum)
            throw new InvalidDataException("Incomplete or oversized event.");

        return string.Create(length, (pattern, values), static (destination, source) =>
        {
            ReadOnlySpan<char> remaining = source.pattern;
            foreach (Range part in source.values.AsSpan().Split(Separator))
            {
                int slot = remaining.IndexOf(Separator);
                ReadOnlySpan<char> field = source.values.AsSpan()[part];
                remaining[..slot].CopyTo(destination);
                field.CopyTo(destination[slot..]);
                destination = destination[(slot + field.Length)..];
                remaining = remaining[(slot + 1)..];
            }
            remaining.CopyTo(destination);
        });
    }
}
