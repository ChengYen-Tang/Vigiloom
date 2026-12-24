using System.Globalization;
using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Processes;

public static class ListenerReader
{
    [SupportedOSPlatform("linux")]
    public static async Task<InventoryReadResult<ListenerObservation>> ReadAsync(CancellationToken token)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ss");
        string executable = File.Exists(bundled) ? bundled : "/usr/bin/ss";
        (InventoryReadStatus Status, string Output) command = await CommandReader.ReadAsync(executable, ["-H", "-l", "-n", "-t", "-u", "-p"], token);
        return Parse(command.Output, command.Status, token);
    }

    internal static InventoryReadResult<ListenerObservation> Parse(string text, InventoryReadStatus status, CancellationToken token)
    {
        if (status is not (InventoryReadStatus.Complete or InventoryReadStatus.Partial)) return new(status, []);
        bool partial = status == InventoryReadStatus.Partial;
        InventoryPartialReason reasons = partial ? InventoryPartialReason.Truncated : 0;
        List<ListenerObservation> result = new();
        Span<Range> fields = stackalloc Range[6];
        ReadOnlySpan<char> output = text;
        foreach (Range lineRange in output.Split('\n'))
        {
            ReadOnlySpan<char> line = output[lineRange];
            if (line.IsEmpty) continue;
            token.ThrowIfCancellationRequested();
            if (line.SplitAny(fields, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries) < 6)
            { partial = true; continue; }
            string? protocol = line[fields[0]] switch { "tcp" => "tcp", "udp" => "udp", _ => null };
            if (protocol is null) { partial = true; continue; }
            ReadOnlySpan<char> local = line[fields[4]];
            int separator = local.LastIndexOf(':');
            if (separator < 1 || !int.TryParse(local[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            { partial = true; continue; }
            ReadOnlySpan<char> addressField = local[..separator];
            if (addressField[0] == '[' && addressField[^1] == ']') addressField = addressField[1..^1];
            if (addressField.IsWhiteSpace() || addressField.Length > 256 || ContainsControl(addressField))
            { partial = true; continue; }
            (HashSet<int?> ids, bool overflow) = ReadProcessIds(line);
            partial |= overflow;
            if (overflow) reasons |= InventoryPartialReason.Truncated;
            if (ids.Count == 0) { partial = true; reasons |= InventoryPartialReason.OwnerUnavailable; ids.Add(null); }
            string address = addressField.ToString();
            foreach (int? id in ids)
            {
                if (result.Count >= 20_000) { partial = true; reasons |= InventoryPartialReason.Truncated; break; }
                result.Add(new(protocol, address, port, id));
            }
        }
        return new(partial ? InventoryReadStatus.Partial : InventoryReadStatus.Complete, result,
            partial ? reasons == 0 ? InventoryPartialReason.Other : reasons : null);
    }

    private static bool ContainsControl(ReadOnlySpan<char> value)
    {
        foreach (char character in value)
            if (char.IsControl(character)) return true;
        return false;
    }

    internal static (HashSet<int?> Ids, bool Overflow) ReadProcessIds(ReadOnlySpan<char> line)
    {
        HashSet<int?>? result = new();
        bool quoted = false;
        bool escaped = false;
        for (int index = 0; index < line.Length; index++)
        {
            char current = line[index];
            if (quoted && escaped) { escaped = false; continue; }
            if (quoted && current == '\\') { escaped = true; continue; }
            if (current == '"') { quoted = !quoted; continue; }
            if (quoted || !line[index..].StartsWith(",pid=", StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> remaining = line[(index + 5)..];
            int length = 0;
            while (length < remaining.Length && char.IsAsciiDigit(remaining[length])) length++;
            if (length > 0 && int.TryParse(remaining[..length], NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                if (result.Count >= 20_000 && !result.Contains(pid)) return (result, true);
                result.Add(pid);
            }
            index += 4 + length;
        }
        return (result, false);
    }
}
