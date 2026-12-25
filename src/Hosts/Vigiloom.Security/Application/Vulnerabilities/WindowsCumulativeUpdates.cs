using Vigiloom.Contracts.Vulnerabilities;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Extends verified Catalog replacements through explicit MSRC links for one OS product.</summary>
internal static class WindowsCumulativeUpdates
{
    internal static Dictionary<string, WindowsCumulativeReference> Resolve(WindowsProductAssessment assessment,
        Dictionary<string, HashSet<WindowsCatalogReference>> replacements, Dictionary<string, bool> installed,
        CancellationToken token)
    {
        Dictionary<string, WindowsCumulativeReference> result = new(StringComparer.Ordinal);
        if (assessment.RunningBuild is not { Revision: > 0 } running || replacements.Count == 0 ||
            assessment.Candidates is null) return result;

        // Never infer a fix from KB ordering or the build number alone. Conflicting
        // revisions and ambiguous predecessor lists break the chain at that KB.
        Dictionary<string, Patch?> patches = new(StringComparer.Ordinal);
        foreach (WindowsProductCandidate candidate in assessment.Candidates)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.ProductReference != true || candidate.OtherProductStatus) continue;
            foreach (MsrcRemediation fix in candidate.Remediations)
            {
                if (fix.Subtype != "Security Update" || WindowsPatchCorrelation.NormalizeKb(fix.Description) is not string kb ||
                    !Version.TryParse(fix.FixedBuild, out Version? build) || build.Revision <= 0 ||
                    build.Major != running.Major || build.Minor != running.Minor || build.Build != running.Build) continue;
                string? previous = WindowsPatchCorrelation.NormalizeKb(fix.Supersedence?.Trim());
                Patch patch = new(build, previous);
                if (!patches.TryAdd(kb, patch) && patches[kb] != patch) patches[kb] = null;
            }
        }

        // The root must be an installed cumulative update at the running build,
        // independently identified by the Catalog. Do not cross a pending reboot.
        string[] roots = installed.Where(x => !x.Value && patches.GetValueOrDefault(x.Key)?.Build == running)
            .Select(x => x.Key).Take(2).ToArray();
        if (roots.Length != 1) return result;
        string root = roots[0];
        string installedBuild = running.ToString();
        foreach ((string start, HashSet<WindowsCatalogReference> references) in replacements)
        {
            token.ThrowIfCancellationRequested();
            if (!references.Any(x => x.InstalledKb == root)) continue;
            string kb = start;
            Version last = running;
            while (patches.GetValueOrDefault(kb) is { } patch && patch.Build < last &&
                   !installed.GetValueOrDefault(kb) &&
                   result.TryAdd(kb, new(root, installedBuild, kb, patch.Build.ToString())))
            {
                if (patch.Previous is null) break;
                last = patch.Build;
                kb = patch.Previous;
            }
        }
        return result;
    }

    private sealed record Patch(Version Build, string? Previous);
}
