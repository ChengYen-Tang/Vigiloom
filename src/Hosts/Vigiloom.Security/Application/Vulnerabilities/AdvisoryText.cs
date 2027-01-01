using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed partial record AdvisoryText(string? Title, string? Description, decimal? Cvss = null)
{
    internal static AdvisoryText Microsoft(JsonElement entry)
    {
        string? title = entry.TryGetProperty("Title", out JsonElement heading) ? Text(heading, "Value", 512) : null;
        string? description = null;
        if (entry.TryGetProperty("Notes", out JsonElement notes) && notes.ValueKind == JsonValueKind.Array)
            foreach (JsonElement note in notes.EnumerateArray())
            {
                if (Text(note, "Title", 64) != "Description") continue;
                description = Text(note, "Value", 4096);
                if (description is not null) break;
            }

        // Scores can differ by product. A single number is meaningful only when the source agrees.
        decimal? score = null;
        if (entry.TryGetProperty("CVSSScoreSets", out JsonElement scores) && scores.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in scores.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("BaseScore", out JsonElement value) ||
                    value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out decimal current) ||
                    current is < 0 or > 10 || score.HasValue && current != score)
                    return new(title, description);
                score = current;
            }
        return new(title, description, score);
    }

    internal static string? Text(JsonElement parent, string key, int limit) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String ? Clean(value.GetString(), limit) : null;

    internal static string? Clean(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 65_536) return null;
        string plain = Whitespace().Replace(WebUtility.HtmlDecode(Tags().Replace(value, " ")), " ").Trim();
        if (plain.Length == 0) return null;
        if (plain.Length <= limit) return plain;
        return plain[..(char.IsHighSurrogate(plain[limit - 1]) ? limit - 1 : limit)] + "…";
    }

    [GeneratedRegex(@"</?[A-Za-z][^<>]*>", RegexOptions.NonBacktracking)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking)]
    private static partial Regex Whitespace();
}
