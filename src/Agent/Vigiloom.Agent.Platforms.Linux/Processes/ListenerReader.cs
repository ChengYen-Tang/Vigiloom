using System.Globalization;
using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Processes;

[SupportedOSPlatform("linux")]
public static class ListenerReader
{
    public static async Task<InventoryReadResult<ListenerObservation>> ReadAsync(CancellationToken token)
    {
        (InventoryReadStatus Status, string Output) command = await CommandReader.ReadAsync("/usr/bin/ss", ["-H", "-l", "-n", "-t", "-u", "-p"], token);
        if (command.Status is not (InventoryReadStatus.Complete or InventoryReadStatus.Partial)) return new(command.Status, []);
        bool partial = command.Status == InventoryReadStatus.Partial;
        InventoryPartialReason reasons = partial ? InventoryPartialReason.Truncated : 0;
        List<ListenerObservation> result = new();
        foreach (string? line in command.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6 || fields[0] is not ("tcp" or "udp")) { partial = true; continue; }
            string? local = fields[4];
            int separator = local.LastIndexOf(':');
            if (separator < 1 || !int.TryParse(local.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            { partial = true; continue; }
            string? address = local[..separator];
            if (address.StartsWith('[') && address.EndsWith(']')) address = address[1..^1];
            if (string.IsNullOrWhiteSpace(address) || address.Length > 256 || address.Any(char.IsControl)) { partial = true; continue; }
            (HashSet<int?> ids, bool overflow) = ReadProcessIds(line);
            partial |= overflow;
            if (overflow) reasons |= InventoryPartialReason.Truncated;
            if (ids.Count == 0) { partial = true; reasons |= InventoryPartialReason.OwnerUnavailable; ids.Add(null); }
            foreach (int? id in ids)
            {
                if (result.Count >= 20_000) { partial = true; reasons |= InventoryPartialReason.Truncated; break; }
                result.Add(new(fields[0], address, port, id));
            }
        }
        return new(partial ? InventoryReadStatus.Partial : InventoryReadStatus.Complete, result,
            partial ? reasons == 0 ? InventoryPartialReason.Other : reasons : null);
    }

    internal static (HashSet<int?> Ids, bool Overflow) ReadProcessIds(string line)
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
            if (quoted || !line.AsSpan(index).StartsWith(",pid=", StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> remaining = line.AsSpan(index + 5);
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
