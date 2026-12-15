using System.Globalization;
using System.Text.Json;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed record MsrcCatalogEntry(string Id, DateTimeOffset ModifiedAt);

/// <summary>Parses the complete update index. Pagination or malformed data cannot be mistaken for complete coverage.</summary>
internal static class MsrcCatalogReader
{
    internal static IReadOnlyList<MsrcCatalogEntry> Read(ReadOnlyMemory<byte> json, int maximumBytes, int maximumEntries)
    {
        if (maximumBytes <= 0 || maximumEntries <= 0 || json.Length == 0 || json.Length > maximumBytes)
            throw new InvalidDataException("MSRC catalog exceeds its bounds.");
        try
        {
            Utf8JsonReader reader = new(json.Span, new JsonReaderOptions { MaxDepth = 16 });
            Stack<HashSet<string>>? keys = new();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject) keys.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) keys.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && !keys.Peek().Add(reader.GetString()!)) throw Invalid();
            }
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("@odata.nextLink", out _) || root.TryGetProperty("@odata.deltaLink", out _)) throw Invalid();
            List<MsrcCatalogEntry> entries = new();
            HashSet<string>? seen = new(StringComparer.Ordinal);
            int count = 0;
            foreach (JsonElement item in root.GetProperty("value").EnumerateArray())
            {
                string? id = item.GetProperty("ID").GetString();
                string? modified = item.GetProperty("CurrentReleaseDate").GetString();
                if (!ValidId(id) || !seen.Add(id!) || modified is null || !(modified.EndsWith("Z", StringComparison.Ordinal) || modified.EndsWith("+00:00", StringComparison.Ordinal)) || !DateTimeOffset.TryParse(modified, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTimeOffset timestamp) || timestamp.Offset != TimeSpan.Zero || ++count > maximumEntries) throw Invalid();
                entries.Add(new(id!, timestamp));
            }
            if (entries.Count == 0) throw Invalid();
            return entries;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new InvalidDataException("Invalid MSRC catalog.", error); }
    }

    internal static bool ValidId(string? id)
    {
        if (id is null || id.Length is < 8 or > 16) return false;
        // MSRC publishes distinct documents under both 2026-Dec and Dec-2026.
        if (id.Length == 8 && id[3] == '-')
            return ValidYear(id.AsSpan(4)) && Months.Contains(id[..3]);
        return id[4] == '-' && ValidYear(id.AsSpan(0, 4)) && Months.Contains(id[5..8]) &&
            (id.Length == 8 || id.Length > 9 && id[8] == '-' && !id.AsSpan(9).ContainsAnyExceptInRange('A', 'Z'));
    }

    private static readonly HashSet<string> Months = new(StringComparer.OrdinalIgnoreCase)
        { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

    private static bool ValidYear(ReadOnlySpan<char> year) =>
        !year.ContainsAnyExceptInRange('0', '9') && !year.SequenceEqual("0000");

    private static InvalidDataException Invalid() => new("Invalid MSRC catalog.");
}
