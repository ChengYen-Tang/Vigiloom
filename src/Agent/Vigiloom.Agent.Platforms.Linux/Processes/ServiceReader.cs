using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Contracts;

namespace Vigiloom.Agent.Platforms.Linux.Processes;

public static class ServiceReader
{
    [SupportedOSPlatform("linux")]
    public static async Task<InventoryReadResult<ServiceObservation>> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists("/run/systemd/system")) return new(InventoryReadStatus.Unsupported, []);
        const string executable = "/usr/bin/systemctl";
        (InventoryReadStatus Status, string Output) files = await CommandReader.ReadAsync(executable,
            ["list-unit-files", "--type=service", "--no-legend", "--no-pager", "--plain"], token);
        (InventoryReadStatus Status, string Output) loaded = await CommandReader.ReadAsync(executable,
            ["show", "--all", "--type=service", "--property=Id", "--property=Description", "--property=ActiveState", "--property=UnitFileState", "--no-pager", "*.service"], token);
        return Parse(files, loaded, token);
    }

    internal static InventoryReadResult<ServiceObservation> Parse((InventoryReadStatus Status, string Output) files,
        (InventoryReadStatus Status, string Output) loaded, CancellationToken token)
    {
        if (files.Status is not (InventoryReadStatus.Complete or InventoryReadStatus.Partial) &&
            loaded.Status is not (InventoryReadStatus.Complete or InventoryReadStatus.Partial))
            return new(files.Status == InventoryReadStatus.PermissionDenied || loaded.Status == InventoryReadStatus.PermissionDenied
                ? InventoryReadStatus.PermissionDenied : InventoryReadStatus.Error, []);

        bool partial = files.Status != InventoryReadStatus.Complete || loaded.Status != InventoryReadStatus.Complete;
        Dictionary<string, ServiceObservation> entries = new(StringComparer.Ordinal);
        Span<Range> fields = stackalloc Range[3];
        ReadOnlySpan<char> units = files.Output;
        foreach (Range row in units.Split('\n'))
        {
            ReadOnlySpan<char> line = units[row];
            if (line.IsEmpty) continue;
            token.ThrowIfCancellationRequested();
            if (line.SplitAny(fields, ReadOnlySpan<char>.Empty, StringSplitOptions.RemoveEmptyEntries) < 2)
            { partial = true; continue; }
            string id = line[fields[0]].ToString();
            string startup = line[fields[1]].ToString();
            if (!Valid(id) || !Valid(startup)) { partial = true; continue; }
            if (entries.Count >= 20_000) { partial = true; break; }
            entries[id] = new(id, id, loaded.Status == InventoryReadStatus.Complete ? "not-loaded" : "unknown", startup);
        }
        ReadOnlySpan<char> properties = loaded.Output;
        foreach (Range section in properties.Split("\n\n"))
        {
            ReadOnlySpan<char> block = properties[section];
            if (block.IsEmpty) continue;
            token.ThrowIfCancellationRequested();
            string? id = null, name = null, status = null, mode = null;
            foreach (Range row in block.Split('\n'))
            {
                ReadOnlySpan<char> line = block[row];
                if (line.IsEmpty) continue;
                int split = line.IndexOf('=');
                if (split < 0) { partial = true; continue; }
                ReadOnlySpan<char> value = line[(split + 1)..].TrimEnd('\r');
                switch (line[..split])
                {
                    case "Id": id = value.ToString(); break;
                    case "Description": name = value.ToString(); break;
                    case "ActiveState": status = value.ToString(); break;
                    case "UnitFileState": mode = value.ToString(); break;
                }
            }
            if (!Valid(id) || !Valid(status)) { partial = true; continue; }
            if (!entries.ContainsKey(id!) && entries.Count >= 20_000) { partial = true; break; }
            string display = Valid(name) ? name! : id!;
            string? startup = Valid(mode) ? mode : entries.GetValueOrDefault(id!)?.StartupMode;
            entries[id!] = new(id!, display, status!, startup);
        }
        return new(partial ? InventoryReadStatus.Partial : InventoryReadStatus.Complete, entries.Values.ToArray());
    }

    private static bool Valid(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 2048 && !TextValidation.ContainsControl(text);
}
