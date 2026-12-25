using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

internal static class FedoraMatch
{
    internal static List<LinuxPackageFinding> Evaluate(IEnumerable<InventoryEntry> packages,
        ILookup<(string, string), (string Id, RpmVersion Fix)> index, CancellationToken token)
    {
        List<LinuxPackageFinding> findings = [];
        foreach (IGrouping<(string Name, string? Architecture), InventoryEntry> group in packages.GroupBy(p => (p.Name, p.Architecture)))
        {
            token.ThrowIfCancellationRequested();
            InventoryEntry item = group.First();
            string key = $"{item.Name}.{item.Architecture}";
            bool supported = item is { Supplier: "Fedora Project", Architecture: { Length: > 0 and <= 128 }, Name.Length: <= 256 } &&
                !group.Skip(1).Any() && RpmVersion.Parse(item.Version) is not null;
            if (!supported || !index.Contains((item.Name, item.Architecture!)))
            {
                findings.Add(new(key, null, MatchState.Unknown, PackageOrigin.Unknown,
                    supported ? LinuxFindingReason.NoAdvisoryEvidence : LinuxFindingReason.MissingPackageIdentity,
                    item.Name, item.Version, item.Version, item.Architecture));
                continue;
            }
            RpmVersion installed = RpmVersion.Parse(item.Version)!.Value;
            foreach (IGrouping<string, (string Id, RpmVersion Fix)> advisory in index[(item.Name, item.Architecture!)].GroupBy(x => x.Id))
            {
                bool ambiguous = advisory.Skip(1).Any();
                RpmVersion fix = advisory.First().Fix;
                MatchState state = ambiguous ? MatchState.Unknown : installed.CompareTo(fix) >= 0 ? MatchState.Fixed : MatchState.Affected;
                findings.Add(new(key, advisory.Key, state, PackageOrigin.AssumedDistribution,
                    ambiguous ? LinuxFindingReason.AmbiguousVendorEvidence : LinuxFindingReason.VendorRange,
                    item.Name, item.Version, item.Version, item.Architecture, FixedVersion: ambiguous ? null : fix.ToString()));
            }
        }
        return findings;
    }
}
