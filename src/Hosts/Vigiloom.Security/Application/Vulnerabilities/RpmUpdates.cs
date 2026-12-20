using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Projects the verified DNF cache evidence. An available update is not a confirmed CVE finding.</summary>
internal static class RpmUpdates
{
    private const int PageSize = 50;

    internal static async Task<CurrentVulnerabilityPage> ReadAsync(SecurityAnalysisDbContext db, InventoryOwner owner,
        HostInventoryEvidence host, DateTimeOffset now, TimeSpan maximumAge, int page, string? search, int? state, CancellationToken token)
    {
        string distribution = $"{host.Host.DistributionId} {host.Host.DistributionVersion}".TrimEnd();
        (LinuxInventoryStatus status, Domain.Inventory.InventorySnapshot? snapshot, InventoryChunk[]? chunks) =
            await LinuxInventory.LoadSourceAsync(db, owner, InventorySource.LinuxRpm, now, maximumAge, token);
        if (status != LinuxInventoryStatus.Ready || snapshot is null || chunks is null)
            return Unavailable(status == LinuxInventoryStatus.Stale ? VulnerabilityCoverageStatus.Stale : VulnerabilityCoverageStatus.Missing);
        if (snapshot.TotalItems == 0 || string.IsNullOrWhiteSpace(host.Host.DistributionVersion))
            return Unavailable(VulnerabilityCoverageStatus.Missing);

        string release = $"{host.Host.DistributionId}:{host.Host.DistributionVersion}";
        Dictionary<(string Name, string Architecture), string?> versions = new();
        List<RpmUpdateRow> matches = [];
        foreach (InventoryChunk chunk in chunks)
        foreach (InventoryEntry package in chunk.Items)
        {
            if (package.RpmUpdates is null || package.RpmRelease != release) return Unavailable(VulnerabilityCoverageStatus.Missing);
            (string, string) identity = (package.Name, package.Architecture!);
            if (!versions.TryAdd(identity, package.Version)) versions[identity] = null;
            foreach (RpmSecurityUpdate update in package.RpmUpdates)
            {
                if (state is not (null or 0) || !string.IsNullOrEmpty(search) &&
                    !package.Name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !update.Advisory.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                matches.Add(new(update.Advisory, update.Severity, package.Name, package.Architecture!, null, update.FixedVersion));
            }
        }

        int current = await db.InventorySources.AsNoTracking().CountAsync(x => x.AgentId == owner.AgentId &&
            x.DeviceId == owner.DeviceId && x.DeviceGeneration == owner.DeviceGeneration && x.LastOutcome == InventoryOutcome.Complete &&
            x.LastStatus == Domain.Inventory.InventorySnapshotStatus.Complete &&
            (x.Source == InventorySource.LinuxRpm && x.CurrentGeneration == snapshot.Generation ||
             x.Source == InventorySource.HostSystem && x.CurrentGeneration == host.Generation), token);
        if (current != 2) return Unavailable(VulnerabilityCoverageStatus.Stale);

        int skip = (page - 1) * PageSize;
        RpmUpdateRow[] rows = matches.OrderBy(x => x.Advisory, StringComparer.Ordinal).ThenBy(x => x.Package, StringComparer.Ordinal)
            .ThenBy(x => x.Architecture, StringComparer.Ordinal).ThenBy(x => x.FixedVersion, StringComparer.Ordinal)
            .Skip(skip).Take(PageSize).Select(x => x with { InstalledVersion = versions[(x.Package, x.Architecture)] }).ToArray();
        return new(VulnerabilityCoverageStatus.UpdatesOnly, snapshot.TotalItems, snapshot.TotalItems, [], page, matches.Count > skip + PageSize,
            SourceProvider: "DNF", Rpm: new(distribution, snapshot.ObservedAt, rows));

        CurrentVulnerabilityPage Unavailable(VulnerabilityCoverageStatus reason) =>
            new(reason, 0, 0, [], page, false, SourceProvider: "DNF", Rpm: new(distribution, null, []));
    }
}
