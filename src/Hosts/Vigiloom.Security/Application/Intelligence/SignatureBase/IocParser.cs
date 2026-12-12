using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vigiloom.Security.Application.Intelligence.SignatureBase;

internal sealed record IocLine(int Number, string Kind, string? Value, string? Reason);

/// <summary>Classifies known file formats without performing a match or executing source expressions.</summary>
internal static class IocParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly SearchValues<char> DomainCharacters = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-");
    private static readonly SearchValues<char> AsciiLetters = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");

    internal static IEnumerable<IocLine> Parse(string path, byte[] content)
    {
        foreach (IocLine line in ParseText(path, Decode(content))) yield return line;
    }

    internal static string Decode(byte[] content)
    {
        try { return StrictUtf8.GetString(content); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid IOC source encoding.", error); }
    }

    internal static IEnumerable<IocLine> ParseText(string path, string text)
    {
        int number = 0;
        int offset = 0;
        while (offset < text.Length)
        {
            ReadOnlySpan<char> input = ReadLine(text, ref offset).Trim();
            number++;
            if (number > 100_000) throw new InvalidDataException("IOC source contains too many lines.");
            if (input.IsEmpty || input[0] == '#') continue;
            yield return ParseLine(path, input, number);
        }
    }

    // Match StringReader: only CR, LF and CRLF delimit source lines.
    internal static ReadOnlySpan<char> ReadLine(string text, ref int offset)
    {
        ReadOnlySpan<char> remaining = text.AsSpan(offset);
        int end = remaining.IndexOfAny('\r', '\n');
        if (end < 0)
        {
            offset = text.Length;
            return remaining;
        }
        offset += end + 1;
        if (remaining[end] == '\r' && offset < text.Length && text[offset] == '\n') offset++;
        return remaining[..end];
    }

    private static IocLine ParseLine(string path, ReadOnlySpan<char> input, int number)
    {
        if (input.Length > 2048) return new(number, "unsupported", null, "line-too-long");
        if (path == "iocs/hash-iocs.txt")
        {
            int separator = input.IndexOf(';');
            ReadOnlySpan<char> hash = (separator < 0 ? input : input[..separator]).Trim();
            string? kind = hash.Length switch { 32 => "md5", 40 => "sha1", 64 => "sha256", _ => null };
            if (kind is null || hash.ContainsAnyExcept(HexDigits))
                return new(number, "unsupported", input.ToString(), "invalid-hash");
            string normalized = string.Create(hash.Length, hash, static (destination, source) => source.ToLowerInvariant(destination));
            return new(number, kind, normalized, null);
        }
        if (path == "iocs/c2-iocs.txt")
        {
            if (!input.Contains('%') && IPAddress.TryParse(input, out IPAddress? address))
            {
                string normalized = address.ToString();
                return address.AddressFamily == AddressFamily.InterNetwork && !input.SequenceEqual(normalized)
                    ? new(number, "unsupported", input.ToString(), "noncanonical-ip")
                    : new(number, "ip", normalized, null);
            }
            string value = input.ToString();
            return IsDomain(value) ? new(number, "domain", value, null) : new(number, "unsupported", value, "invalid-c2");
        }
        return new(number, "unsupported", input.ToString(), path == "iocs/filename-iocs.txt"
            ? "filename-regex-not-supported" : "unrecognized-ioc-format");
    }

    private static bool IsDomain(string input)
    {
        if (input.Length > 253 || Uri.CheckHostName(input) != UriHostNameType.Dns) return false;
        int lastDot = input.LastIndexOf('.');
        if (lastDot < 0 || !input.AsSpan(lastDot + 1).ContainsAny(AsciiLetters)) return false;
        ReadOnlySpan<char> domain = input;
        foreach (Range range in domain.Split('.'))
        {
            ReadOnlySpan<char> label = domain[range];
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || label.ContainsAnyExcept(DomainCharacters))
                return false;
        }
        return true;
    }
}
