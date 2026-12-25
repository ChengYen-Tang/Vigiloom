using Vigiloom.Contracts.Vulnerabilities;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Retains only the fields needed to explain a Windows Update observation.</summary>
internal sealed class MsrcUpdateSummary(string? product)
{
    private const int MaximumRemediations = 10;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    internal void Add(MsrcCandidate candidate)
    {
        string cve = candidate.Advisory.Cve;
        if (!entries.TryGetValue(cve, out Entry? entry)) entries.Add(cve, entry = new());
        // Lookup visits each document once. Duplicate CVEs in a document are ambiguous.
        if (entry.LastDocument != candidate.DocumentId)
        {
            entry.LastDocument = candidate.DocumentId;
            entry.Documents++;
        }
        entry.ActionRequired |= candidate.Advisory.HasCustomerActionNotice;
        if (product is null || entry.Ambiguous) return;
        bool? match = MsrcWindowsProduct.HasProductReference(candidate, product);
        if (match is null) entry.Ambiguous = true;
        if (match != true) return;
        entry.ProductDocuments++;
        foreach (MsrcRemediation fix in candidate.Advisory.Remediations)
        {
            if (entry.Fixes.Count > MaximumRemediations) break;
            if (candidate.Document.Products.TryGetValue(fix.ProductId, out string? name) && name == product)
                entry.Fixes.Add(new(candidate.DocumentId, fix.Description, fix.FixedBuild, fix.Subtype));
        }
    }

    internal WindowsUpdateCve Read(string cve, IReadOnlyList<string> observedKbs, bool ready, bool stale)
    {
        if (!ready) return new(cve, null, null, null, false, false);
        entries.TryGetValue(cve, out Entry? entry);
        bool scoped = !stale && product is not null && entry?.Ambiguous != true;
        return new(cve, entry?.Documents ?? 0, scoped ? entry?.ProductDocuments ?? 0 : null,
            scoped ? entry?.Fixes.Take(MaximumRemediations).Select(fix => fix with
            {
                MatchesObservedKb = WindowsVulnerabilityEvidence.MatchesKb(fix.Description, observedKbs)
            }).ToArray() : null,
            scoped && entry?.Fixes.Count > MaximumRemediations, !stale && entry?.ActionRequired == true);
    }

    private sealed class Entry
    {
        internal string? LastDocument;
        internal int Documents;
        internal int ProductDocuments;
        internal bool ActionRequired;
        internal bool Ambiguous;
        internal HashSet<WindowsRemediationEvidence> Fixes { get; } = [];
    }
}
