using Vigiloom.Contracts.Events;
using Vigiloom.Web.Client.Services;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Events;

internal static class TimelineText
{
    public static string Time(EventTimelineEntry entry, BrowserTime localTime)
    {
        string timestamp = localTime.Format(entry.Time, "MM/dd HH:mm:ss");
        return entry.Source == "host-log" ? $"{timestamp} {T("收件", "收件", "received")}" : timestamp;
    }

    public static string Unknown(Guid id) => $"{T("名稱不明", "名称未知", "Unknown")} · {id.ToString("N")[^8..]}";

    private const string HostPrefix = "主機日誌：";

    public static string Source(EventTimelineEntry entry) =>
        entry.Source == "host-log" && entry.Summary.StartsWith(HostPrefix, StringComparison.Ordinal)
            ? entry.Summary[HostPrefix.Length..] : Investigation.SourceLabel(entry.Source);

    public static string Preview(EventTimelineEntry entry)
    {
        if (entry.Source != "host-log" || string.IsNullOrWhiteSpace(entry.Evidence)) return entry.Summary;
        return entry.Summary.StartsWith(HostPrefix, StringComparison.Ordinal) ? entry.Evidence : $"{entry.Summary} · {entry.Evidence}";
    }
}
