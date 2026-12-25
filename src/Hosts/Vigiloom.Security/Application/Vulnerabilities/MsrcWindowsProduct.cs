using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Maps only explicitly validated host identities to MSRC product labels.</summary>
internal static class MsrcWindowsProduct
{
    internal const string Windows11Version26H2 = "Windows 11 Version 26H2 for x64-based Systems";

    internal static string? ProductName(InventoryEntry? host)
    {
        if (host is null || host.OperatingSystemFamily != "Windows" ||
            !string.Equals(host.Architecture, "X64", StringComparison.OrdinalIgnoreCase)) return null;
        if (host is { WindowsInstallationType: "Client", WindowsEdition: "Enterprise", WindowsBuild: 26300, WindowsRelease: "26H2" })
            return Windows11Version26H2;
        if (host.WindowsEdition is not ("ServerStandard" or "ServerDatacenter")) return null;
        string? product = (host.WindowsBuild, host.WindowsRelease) switch
        {
            (14393, "1607") => "Windows Server 2016",
            (17763, "1809") => "Windows Server 2019",
            (20348, "21H2") => "Windows Server 2022",
            (26100, "24H2") => "Windows Server 2025",
            _ => null
        };
        if (product is null) return null;
        return host.WindowsInstallationType switch
        {
            "Server" => product,
            "Server Core" => $"{product} (Server Core installation)",
            _ => null
        };
    }

    // A missing reference is not a safety conclusion. Any unresolved ID invalidates the entire match.
    internal static MsrcProductMatch Match(MsrcCandidate candidate, string productName)
    {
        MsrcDocument document = candidate.Document;
        MsrcAdvisory advisory = candidate.Advisory;
        MsrcProductMatch unknown = new(candidate, productName, null, false, false);
        if (document.DuplicateAdvisoryIds.Contains(advisory.Cve) || advisory.HasUnscopedStatus) return unknown;

        string? matched = null;
        bool affected = false;
        bool other = false;
        foreach (MsrcProductStatus status in advisory.ProductStatuses)
        {
            if (!Resolve(status.ProductId)) return unknown;
            if (matched != status.ProductId) continue;
            // CVRF type 3 denotes Known Affected. A second status can coexist with it.
            if (status.Type == 3) affected = true;
            else other = true;
        }
        foreach (MsrcRemediation fix in advisory.Remediations)
            if (!Resolve(fix.ProductId)) return unknown;
        return new(candidate, productName, matched is not null, affected, other);

        // Distinct IDs with the same label matter only when this advisory references both.
        bool Resolve(string id)
        {
            if (document.AmbiguousProductIds.Contains(id) || !document.Products.TryGetValue(id, out string? name)) return false;
            if (name != productName) return true;
            matched ??= id;
            return matched == id;
        }
    }
}

internal readonly record struct MsrcProductMatch(MsrcCandidate Candidate, string Product, bool? Referenced,
    bool VendorKnownAffected, bool HasOtherProductStatus)
{
    internal string[] Severities()
    {
        if (Referenced != true || Candidate.Advisory.Severities is not { Count: > 0 } severities) return [];
        MsrcDocument document = Candidate.Document;
        string product = Product;
        return severities.Where(x => !document.AmbiguousProductIds.Contains(x.ProductId) &&
            document.Products.TryGetValue(x.ProductId, out string? name) && name == product)
            .Select(x => x.Value).Distinct(StringComparer.Ordinal).ToArray();
    }
}
