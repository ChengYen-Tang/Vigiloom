using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed record WindowsCveEvidence(string Cve, IReadOnlyList<string> ObservedKbs,
    bool HasCustomerActionNotice, bool RebootObserved, bool AmbiguousProduct, bool VendorKnownAffected = false,
    IReadOnlyList<string>? SupersedingKbs = null, IReadOnlyList<WindowsCatalogReference>? CatalogReferences = null, bool CatalogReferencesTruncated = false,
    string? MicrosoftSeverity = null, WindowsCumulativeReference? Cumulative = null);
internal sealed record WindowsCatalogEvidence(string Product, string InstalledKb, string UpdateId, DateTimeOffset ObservedAt,
    IReadOnlyList<string> SupersededKbs);

/// <summary>Correlates positive installed-KB observations; missing observations are not negative evidence.</summary>
internal static class WindowsPatchCorrelation
{
    // Follow the vendor-remediation/installed-hotfix correlation used by Wazuh.
    internal static MatchState Classify(WindowsCveEvidence evidence, bool catalogComplete)
    {
        if (evidence.AmbiguousProduct || evidence.RebootObserved) return MatchState.Unknown;
        if (evidence.ObservedKbs.Count > 0 || evidence.SupersedingKbs is { Count: > 0 }) return MatchState.Fixed;
        // Product applicability alone cannot rule out an installed superseding update.
        return catalogComplete && evidence.VendorKnownAffected ? MatchState.Affected : MatchState.Unknown;
    }

    internal static IReadOnlyList<WindowsCveEvidence> Correlate(WindowsProductAssessment assessment, IReadOnlyList<WindowsCatalogEvidence>? catalog = null, DateTimeOffset? now = null, CancellationToken token = default)
    {
        if (assessment.Status != WindowsEvaluationStatus.Ready || assessment.Candidates is null)
            throw new ArgumentException("A completed product assessment is required.", nameof(assessment));
        if (catalog is not null && now is null) throw new ArgumentException("Catalog observations require a reference time.", nameof(now));
        Dictionary<string, bool>? installed = InstalledKbs(assessment);
        Dictionary<string, HashSet<WindowsCatalogReference>>? replacements = new(StringComparer.Ordinal);
        int totalRelations = 0;
        foreach (WindowsCatalogEvidence? item in catalog ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (item.Product != assessment.Product || item.ObservedAt > now!.Value || item.ObservedAt < now.Value.AddDays(-1) ||
                !Guid.TryParse(item.UpdateId, out Guid updateId) || updateId == Guid.Empty ||
                NormalizeKb(item.InstalledKb) is not { } installedKb || !installed.ContainsKey(installedKb)) continue;
            if (item.SupersededKbs.Count > MicrosoftCatalogCache.MaximumRelationsPerBatch - totalRelations) throw new InvalidDataException("Catalog relations exceed the assessment limit.");
            totalRelations += item.SupersededKbs.Count;
            foreach (string? value in item.SupersededKbs)
            {
                token.ThrowIfCancellationRequested();
                if (NormalizeKb(value) is { } superseded && installedKb != superseded)
                {
                    if (!replacements.TryGetValue(superseded, out HashSet<WindowsCatalogReference>? available)) replacements.Add(superseded, available = []);
                    available.Add(new(installedKb, superseded, updateId, item.ObservedAt));
                }
            }
        }
        Dictionary<string, WindowsCumulativeReference> chain = WindowsCumulativeUpdates.Resolve(assessment, replacements, installed, token);
        return assessment.Candidates.GroupBy(x => x.Cve, StringComparer.Ordinal).Select(group =>
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> observed = new(StringComparer.Ordinal);
            HashSet<string> superseding = new(StringComparer.Ordinal);
            HashSet<WindowsCatalogReference> references = new();
            bool reboot = false;
            WindowsCumulativeReference? cumulative = null;
            foreach (WindowsProductCandidate candidate in group.Where(item => item.ProductReference == true))
                foreach (MsrcRemediation? fix in candidate.Remediations)
                    if (NormalizeKb(fix.Description) is { } kb)
                    {
                        if (installed.TryGetValue(kb, out bool pending)) { observed.Add(kb); reboot |= pending; }
                        if (chain.TryGetValue(kb, out WindowsCumulativeReference? link) && fix.FixedBuild == link.FixedBuild &&
                            fix.Subtype == "Security Update" && (cumulative is null || string.CompareOrdinal(kb, cumulative.ReplacedKb) < 0))
                            cumulative = link;
                        if (replacements.TryGetValue(kb, out HashSet<WindowsCatalogReference>? newer))
                            foreach (WindowsCatalogReference? reference in newer) { references.Add(reference); superseding.Add(reference.InstalledKb); reboot |= installed[reference.InstalledKb]; }
                    }
            bool knownAffected = group.Any(x => x.VendorKnownAffected);
            bool ambiguous = group.Any(x => x.ProductReference is null) || knownAffected && group.Any(x => x.OtherProductStatus);
            if (observed.Count > 0 || references.Count > 0 || ambiguous || !knownAffected) cumulative = null;
            if (cumulative is not null) superseding.Add(cumulative.InstalledKb);
            WindowsCatalogReference[] orderedReferences = references.OrderBy(x => x.InstalledKb, StringComparer.Ordinal)
                .ThenBy(x => x.SupersededKb, StringComparer.Ordinal).ThenBy(x => x.UpdateId).ThenBy(x => x.ObservedAt).Take(40).ToArray();
            string? severity = group.SelectMany(x => x.Severities ?? []).OrderBy(SeverityRank).FirstOrDefault();
            WindowsCveEvidence? evidence = new(group.Key, observed.Order(StringComparer.Ordinal).ToArray(),
                group.Any(x => x.HasCustomerActionNotice), reboot,
                ambiguous, knownAffected,
                superseding.Order(StringComparer.Ordinal).ToArray(), orderedReferences, references.Count > orderedReferences.Length, severity, cumulative);
            while (evidence.CatalogReferences is { Count: > 0 } included && System.Text.Json.JsonSerializer.Serialize(evidence).Length > 8192)
                evidence = evidence with { CatalogReferences = included.Take(included.Count / 2).ToArray(), CatalogReferencesTruncated = true };
            return evidence;
        }).ToArray();
    }

    private static int SeverityRank(string severity) => severity switch { "Critical" => 0, "Important" => 1, "Moderate" => 2, "Low" => 3, _ => 4 };

    internal static Dictionary<string, bool> InstalledKbs(WindowsProductAssessment assessment)
    {
        Dictionary<string, bool>? installed = new(StringComparer.Ordinal);
        if (assessment.QuickFix is { } quickFix)
            foreach (InventoryEntry? patch in quickFix.Items)
                if (NormalizeKb(patch.Key) is { } kb) installed.TryAdd(kb, false);
        if (assessment.Updates is { } updates)
            foreach (InventoryEntry? update in updates.Items)
                if (update.UpdateInstalled == true)
                    foreach (string? value in update.UpdateKbs ?? [])
                        if (NormalizeKb(value) is { } kb)
                            installed[kb] = installed.GetValueOrDefault(kb) || update.UpdateRebootRequired == true;
        return installed;
    }

    internal static string? NormalizeKb(string? value)
    {
        if (value is null) return null;
        ReadOnlySpan<char> digits = value.AsSpan();
        if (digits.StartsWith("KB", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        return digits.Length is >= 6 and <= 10 && digits.IndexOfAnyExceptInRange('0', '9') < 0 ? digits.ToString() : null;
    }
}
