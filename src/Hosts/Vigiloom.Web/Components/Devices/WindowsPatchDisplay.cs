using Vigiloom.Contracts.Vulnerabilities;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

internal static class WindowsPatchDisplay
{
    internal static string Installed => T("已安裝更新", "已安装更新", "Installed updates");
    internal static string Replaced => T("被取代的更新", "被取代的更新", "Superseded updates");
    internal static string Partial => T("僅列出部分取代關係", "仅列出部分取代关系", "Partial replacement list");

    internal static string InstalledKbs(WindowsFindingDetails? details) => details is null ? "—" :
        Format(details.ObservedKbs.Concat(details.SupersedingKbs ?? []));

    internal static string ReplacedKbs(WindowsFindingDetails? details) =>
        details?.Cumulative is { } link ? $"KB{link.ReplacedKb}" :
        Format(details?.CatalogReferences?.Select(pair => pair.SupersededKb) ?? [], details?.CatalogReferencesTruncated == true);

    private static string Format(IEnumerable<string> kbs, bool truncated = false)
    {
        string text = string.Join(", ", kbs.Distinct(StringComparer.Ordinal).Select(kb => $"KB{kb}"));
        if (truncated) return text.Length == 0 ? Partial : $"{text} · {Partial}";
        return text.Length == 0 ? "—" : text;
    }

    internal static string? Reason(int state, WindowsFindingDetails? details, bool? catalogComplete) => state switch
    {
        3 when details is null => T("缺少更新比對資料", "缺少更新比对数据", "Update evidence is missing"),
        3 when details.AmbiguousProduct => T("公告中的產品或適用狀態有歧義", "公告中的产品或适用状态有歧义", "The advisory has ambiguous product or status information"),
        3 when details.RebootObserved => T("更新要求重新啟動，尚未確認生效", "更新要求重新启动，尚未确认生效", "An update requires a restart. Its effect is unconfirmed."),
        3 when !details.VendorKnownAffected => T("公告未確認此產品受影響", "公告未确认此产品受影响", "The advisory does not confirm this product is affected"),
        3 when catalogComplete != true => T("未找到直接修補，更新取代關係尚未比對完整", "未找到直接修复，更新取代关系尚未比对完整", "No direct patch matched. Replacement coverage is incomplete."),
        3 => T("修補證據不足", "修复证据不足", "Insufficient patch evidence"),
        _ => null
    };
}
