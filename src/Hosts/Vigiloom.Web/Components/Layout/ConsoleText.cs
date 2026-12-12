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

    public static string Number(double? value, string? unit = null) =>
        value is double number ? unit is null ? number.ToString("0.##") : $"{number:0.##} {unit}" : "—";

    public static string Time(DateTimeOffset? value, string pattern = "MM/dd HH:mm") =>
        value?.UtcDateTime.ToString(pattern, CultureInfo.CurrentUICulture) ?? "—";
}
