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

        StringBuilder pattern = new();
        StringBuilder values = new();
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
        StringBuilder xml = new(Math.Min(maximum, pattern.Length + values.Length));
        int start = 0;
        int offset = 0;
        foreach (Range part in values.AsSpan().Split(Separator))
        {
            int slot = pattern.IndexOf(Separator, start);
            if (slot < 0) throw new InvalidDataException("Unexpected event field.");
            xml.Append(pattern, start, slot - start).Append(values.AsSpan()[part]);
            start = slot + 1;
            offset++;
        }
        if (offset == 0 || pattern.AsSpan(start).Contains(Separator) || xml.Length + pattern.Length - start > maximum)
            throw new InvalidDataException("Incomplete or oversized event.");
        return xml.Append(pattern, start, pattern.Length - start).ToString();
    }
}
