using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Inventory;

/// <summary>Only DNF decides which security updates apply. Never update repositories or install packages here.</summary>
public static class DnfReader
{
    internal sealed record Row(string Name, string Architecture, RpmSecurityUpdate Update);

    [SupportedOSPlatform("linux")]
    public static async Task<InventoryReadResult<InventoryEntry>> EnrichAsync(InventoryReadResult<InventoryEntry> rpm, CancellationToken token)
    {
        if (rpm.Status != InventoryReadStatus.Complete || rpm.Items.Count == 0) return rpm;
        LinuxSystemDetails host = await SystemDetailsReader.ReadAsync(token);
        if (RpmSecurityUpdate.Prefix(host.DistributionId) is not string prefix || string.IsNullOrWhiteSpace(host.DistributionVersion)) return rpm;

        InventoryReadResult<Row> pending = await QueryAsync("--updates", token);
        if (pending.Status != InventoryReadStatus.Complete) return rpm;
        // An empty cache can exit successfully. Require positive evidence of this vendor's metadata.
        if (pending.Items.Count == 0)
        {
            InventoryReadResult<Row> installed = await QueryAsync("--installed", token);
            if (installed.Status != InventoryReadStatus.Complete ||
                !installed.Items.Any(row => row.Update.Advisory.StartsWith(prefix, StringComparison.Ordinal))) return rpm;
        }
        return Attach(rpm, pending.Items, $"{host.DistributionId}:{host.DistributionVersion}");
    }

    [SupportedOSPlatform("linux")]
    private static Task<InventoryReadResult<Row>> QueryAsync(string availability, CancellationToken token) =>
        PackageCommand.ReadAsync<Row>("/usr/bin/dnf", ["-q", "--cacheonly", "--color=never", "updateinfo", "list", "--security", availability], Parse, token);

    internal static InventoryReadResult<InventoryEntry> Attach(InventoryReadResult<InventoryEntry> rpm, IReadOnlyList<Row> rows, string release)
    {
        Dictionary<(string Name, string Arch), List<RpmSecurityUpdate>> byPackage = new();
        foreach (Row row in rows.Distinct())
        {
            (string Name, string Arch) key = (row.Name, row.Architecture);
            if (!byPackage.TryGetValue(key, out List<RpmSecurityUpdate>? updates)) byPackage.Add(key, updates = []);
            if (updates.Count >= InventoryChunkCodec.MaximumMembers) return rpm;
            updates.Add(row.Update);
        }

        // DNF identifies name.arch, not which one of multiple installed kernel versions is affected.
        InventoryEntry[] entries = new InventoryEntry[rpm.Items.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            InventoryEntry item = rpm.Items[i];
            (string, string) key = (item.Name, item.Architecture!);
            entries[i] = item with { RpmRelease = release, RpmUpdates = byPackage.Remove(key, out List<RpmSecurityUpdate>? updates) ? updates : [] };
        }
        return byPackage.Count > 0 ? rpm : rpm with { Items = entries };
    }

    internal static (PackageCommand.LineStatus Status, Row? Item) Parse(string line)
    {
        string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0 || fields is ["Name", "Type", "Severity", "Package", "Issued"])
            return (PackageCommand.LineStatus.NotInstalled, null);

        string severity;
        string nevra;
        if (fields.Length >= 4 && fields[1] == "security") // DNF 5
            (severity, nevra) = (fields[2], fields[3]);
        else if (fields.Length >= 3 && fields[1].EndsWith("/Sec.", StringComparison.Ordinal)) // DNF 4
            (severity, nevra) = (fields[1][..^5], fields[2]);
        else return (PackageCommand.LineStatus.Invalid, null);

        int arch = nevra.LastIndexOf('.');
        int release = arch > 0 ? nevra.LastIndexOf('-', arch - 1) : -1;
        int version = release > 0 ? nevra.LastIndexOf('-', release - 1) : -1;
        if (version <= 0 || release <= version + 1 || arch <= release + 1 || arch == nevra.Length - 1 ||
            fields[0].Length > 256 || severity.Length is 0 or > 64 || nevra.Length > 2048 || line.Any(c => char.IsControl(c) && c != '\t'))
            return (PackageCommand.LineStatus.Invalid, null);
        return (PackageCommand.LineStatus.Installed, new(nevra[..version], nevra[(arch + 1)..],
            new(fields[0], severity, nevra[(version + 1)..arch])));
    }
}
