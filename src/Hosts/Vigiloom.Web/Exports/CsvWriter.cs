using System.Globalization;
using System.Text;

namespace Vigiloom.Web.Exports;

internal sealed class CsvWriter(Stream destination) : IAsyncDisposable
{
    private readonly StreamWriter writer = new(destination, new UTF8Encoding(true), 16384, leaveOpen: true) { NewLine = "\r\n" };

    public ValueTask DisposeAsync() => writer.DisposeAsync();

    public Task RowAsync(CancellationToken token, params ReadOnlySpan<object?> values)
    {
        StringBuilder line = new();
        foreach (object? value in values)
        {
            if (line.Length > 0) line.Append(',');
            string field = value switch
            {
                DateTimeOffset date => date.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
                _ => value?.ToString() ?? ""
            };
            line.Append('"');
            if (value is string && NeedsEscape(field)) line.Append('\'');
            line.Append(field.Replace("\"", "\"\"")).Append('"');
        }
        return writer.WriteLineAsync(line.ToString().AsMemory(), token);
    }

    private static bool NeedsEscape(string field)
    {
        if (field is ['\t' or '\r' or '\n', ..]) return true;
        foreach (char character in field)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character) || character == '\uFEFF') continue;
            return character is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠';
        }
        return false;
    }
}
