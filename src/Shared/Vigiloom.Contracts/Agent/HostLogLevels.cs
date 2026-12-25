namespace Vigiloom.Contracts.Agent;

public static class HostLogLevels
{
    // The same numeric code has different meanings in Event Log and journald.
    private static readonly string[] Windows = ["LogAlways", "Critical", "Error", "Warning", "Information", "Verbose"];
    private static readonly string[] Journal = ["Critical", "Critical", "Critical", "Error", "Warning", "Notice", "Information", "Debug"];

    public static string? Display(AgentLogSourceKind kind, string? level)
    {
        if (level is [>= '0' and <= '9'])
        {
            int index = level[0] - '0';
            if (kind == AgentLogSourceKind.WindowsEvent && index < Windows.Length) return Windows[index];
            if (kind == AgentLogSourceKind.Journal && index < Journal.Length) return Journal[index];
        }
        if (string.Equals(level, "WARN", StringComparison.OrdinalIgnoreCase)) return "Warning";
        if (string.Equals(level, "INFO", StringComparison.OrdinalIgnoreCase)) return "Information";
        return level;
    }

    public static string[] Codes(AgentLogSourceKind kind, string level)
    {
        List<string> codes = [level];
        if (level.Equals("Warning", StringComparison.OrdinalIgnoreCase)) codes.Add("Warn");
        if (level.Equals("Information", StringComparison.OrdinalIgnoreCase)) codes.Add("Info");
        string[] names = kind switch
        {
            AgentLogSourceKind.WindowsEvent => Windows,
            AgentLogSourceKind.Journal => Journal,
            _ => []
        };
        for (int i = 0; i < names.Length; i++)
            if (names[i].Equals(level, StringComparison.OrdinalIgnoreCase)) codes.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return [.. codes];
    }
}
