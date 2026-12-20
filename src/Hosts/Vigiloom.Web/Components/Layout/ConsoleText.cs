using System.Globalization;

namespace Vigiloom.Web.Components.Layout;

internal static class ConsoleText
{
    public static string Choose(string traditional, string simplified, string english) => CultureInfo.CurrentUICulture.Name switch
    {
        "zh-Hant" => traditional,
        "zh-Hans" => simplified,
        _ => english
    };

    public static string T(string traditional, string simplified, string english) => Choose(traditional, simplified, english);

    public static string HealthRatio(int? healthy, int total) =>
        total == 0 ? T("無對象", "无对象", "None") : healthy is int count ? $"{count} / {total}" : "—";

    public static string GroupScope(bool excludeSelf) => excludeSelf
        ? T("全部群組（不含 Self）", "全部群组（不含 Self）", "All groups (excluding Self)")
        : T("全部群組", "全部群组", "All groups");

    public static string Number(double? value, string? unit = null) =>
        value is double number ? unit is null ? number.ToString("0.##") : $"{number:0.##} {unit}" : "—";

    public static string Time(DateTimeOffset? value, string pattern = "MM/dd HH:mm") =>
        value?.UtcDateTime.ToString(pattern, CultureInfo.CurrentUICulture) ?? "—";
}
