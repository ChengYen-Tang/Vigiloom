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

    // Null means ambiguous; false is only absence of this product reference, not a safety conclusion.
    internal static bool? HasProductReference(MsrcCandidate candidate, string productName)
    {
        if (candidate.Document.DuplicateAdvisoryIds.Contains(candidate.Advisory.Cve) || candidate.Advisory.HasUnscopedStatus) return null;
        if (candidate.Advisory.ProductStatuses.Any(x => candidate.Document.AmbiguousProductIds.Contains(x.ProductId)) ||
            candidate.Advisory.Remediations.Any(x => candidate.Document.AmbiguousProductIds.Contains(x.ProductId))) return null;
        // Product trees can list the same label under several IDs. Only the IDs
        // actually referenced by this advisory can disambiguate the target.
        string? matched = null;
        foreach (string id in candidate.Advisory.ProductStatuses.Select(status => status.ProductId)
                     .Concat(candidate.Advisory.Remediations.Select(fix => fix.ProductId)))
        {
            if (!candidate.Document.Products.TryGetValue(id, out string? name)) return null;
            if (!string.Equals(name, productName, StringComparison.Ordinal)) continue;
            if (matched is not null && matched != id) return null;
            matched = id;
        }
        return matched is not null;
    }

    // MSRC JSON Type 3 corresponds to "Known Affected" in the same CVRF XML document.
    internal static bool VendorKnownAffected(MsrcCandidate candidate, string productName) =>
        HasProductReference(candidate, productName) == true && candidate.Advisory.ProductStatuses.Any(status => status.Type == 3 &&
            candidate.Document.Products.TryGetValue(status.ProductId, out string? name) && name == productName);

    internal static bool HasOtherProductStatus(MsrcCandidate candidate, string productName) =>
        HasProductReference(candidate, productName) == true && candidate.Advisory.ProductStatuses.Any(status => status.Type != 3 &&
            candidate.Document.Products.TryGetValue(status.ProductId, out string? name) && name == productName);

    internal static string[] Severities(MsrcCandidate candidate, string productName) =>
        HasProductReference(candidate, productName) != true ? [] : (candidate.Advisory.Severities ?? []).Where(x =>
            !candidate.Document.AmbiguousProductIds.Contains(x.ProductId) && candidate.Document.Products.TryGetValue(x.ProductId, out string? name) && name == productName)
            .Select(x => x.Value).Distinct(StringComparer.Ordinal).ToArray();
}
