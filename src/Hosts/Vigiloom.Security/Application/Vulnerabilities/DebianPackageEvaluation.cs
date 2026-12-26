using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.BuildingBlocks.Identifiers;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Matches Debian source packages against the selected security tracker revision.</summary>
internal sealed class DebianPackageEvaluation(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock)
{
    private const int SourcesPerBatch = 64;
    // The previous 40 pages of 250 required a short final page to establish completeness.
    private const int IncompleteAt = 10_000;
    private sealed record Candidate(int Position, string? AdvisoryId, string? Release, string? SourcePackage, int? State, string? FixedVersion);
    private const int MaximumFindings = 250_000;

    internal async Task<LinuxPackageAssessment> EvaluateAsync(InventoryOwner owner, TimeSpan maximumAge, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = clock.GetUtcNow();
        LinuxInventoryEvidence? inventory = await LinuxInventory.LoadAsync(db, owner, now, maximumAge, token, debian: true);
        if (inventory.Status != LinuxInventoryStatus.Ready) return new(LinuxEvaluationStatus.InventoryUnavailable, inventory.Status);
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Key == DebianRevisionStage.SourceKey, token);
        if (source is null || !source.Enabled || source.LastSuccessfulCheckAt is not { } checkedAt ||
            checkedAt > now || checkedAt < now.AddSeconds(-source.StaleAfterSeconds)) return new(LinuxEvaluationStatus.SourceUnavailable);
        Domain.Intelligence.IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == source.Id, token);
        if (active is null || source.LastObservedRevisionId != active.RevisionId ||
            !await DebianRevisionEligibility.IsEligibleAsync(db, source.Id, active.RevisionId, token))
            return new(LinuxEvaluationStatus.SourceUnavailable);

        List<LinuxPackageFinding> findings = new();
        foreach (IGrouping<string?, InventoryEntry>[] groups in inventory.Packages!
            .GroupBy(x => x.SourcePackageName, StringComparer.Ordinal).Chunk(SourcesPerBatch))
        {
            string?[] names = groups.Select(g => g.Key is { Length: <= 256 } name && !string.IsNullOrWhiteSpace(name) ? name : null).ToArray();
            int position = -1;
            int candidates = 0;
            List<InventoryEntry> packages = new();
            await foreach (Candidate advisory in Candidates(db, active.RevisionId, inventory.Ecosystem!, names).WithCancellation(token))
            {
                if (position != advisory.Position)
                {
                    position = advisory.Position;
                    candidates = 0;
                    packages.Clear();
                    foreach (InventoryEntry package in groups[position])
                    {
                        if (names[position] is null || string.IsNullOrWhiteSpace(package.SourcePackageVersion) || string.IsNullOrWhiteSpace(package.Architecture))
                            findings.Add(new(package.Key, null, MatchState.Unknown, PackageOrigin.Unknown, LinuxFindingReason.MissingPackageIdentity,
                                package.SourcePackageName, package.SourcePackageVersion, package.Version, package.Architecture));
                        else packages.Add(package);
                    }
                }
                if (findings.Count > MaximumFindings) return new(LinuxEvaluationStatus.Incomplete);
                if (packages.Count == 0) continue;
                if (++candidates >= IncompleteAt || findings.Count + packages.Count > MaximumFindings)
                    return new(LinuxEvaluationStatus.Incomplete);
                foreach (InventoryEntry package in packages)
                {
                    if (advisory.AdvisoryId is null)
                    {
                        findings.Add(new(package.Key, null, MatchState.Unknown, PackageOrigin.AssumedDistribution,
                            LinuxFindingReason.NoAdvisoryEvidence, package.SourcePackageName, package.SourcePackageVersion, package.Version, package.Architecture));
                        continue;
                    }
                    DebianMatchResult match = DebianMatch.Evaluate(new(inventory.Ecosystem, package.SourcePackageName, package.SourcePackageVersion,
                        package.Architecture, true, PackageOrigin.AssumedDistribution),
                        new(advisory.Release!, advisory.SourcePackage!, (DebianAdvisoryState)advisory.State!.Value, advisory.FixedVersion, null, true));
                    UbuntuFixStatus? fix = match.State == MatchState.Affected
                        ? advisory.FixedVersion is not null ? UbuntuFixStatus.Available : UbuntuFixStatus.NoConfirmedFix
                        : (UbuntuFixStatus?)null;
                    findings.Add(new(package.Key, advisory.AdvisoryId, match.State, match.Origin,
                        match.State == MatchState.Unknown ? LinuxFindingReason.AmbiguousVendorEvidence : LinuxFindingReason.VendorRange,
                        package.SourcePackageName, package.SourcePackageVersion, package.Version, package.Architecture, fix, advisory.FixedVersion));
                }
            }
        }
        return new(LinuxEvaluationStatus.Ready, LinuxInventoryStatus.Ready, active.RevisionId, inventory.HostSnapshotId,
            inventory.PackageSnapshotId, findings, source.Id, inventory.Ecosystem, source.Version, active.Version, ResourceIds.Create(), IsDebian: true);
    }

    // Preserve input order, including packages without advisories, and stream matches without buffering each revision.
    private static IAsyncEnumerable<Candidate> Candidates(SecurityAnalysisDbContext db, Guid revision, string release, string?[] names) =>
        db.Database.SqlQuery<Candidate>($"""
            SELECT CONVERT(int, p.[key]) AS Position, a.AdvisoryId, a.Release, a.SourcePackage, a.State, a.FixedVersion
            FROM OPENJSON({JsonSerializer.Serialize(names)}) AS p
            OUTER APPLY (
                SELECT TOP ({IncompleteAt}) d.RowId, d.AdvisoryId, d.Release, d.SourcePackage, d.State, d.FixedVersion
                FROM security.DebianAdvisories AS d
                WHERE d.RevisionId = {revision} AND d.Release = {release}
                  AND d.SourcePackage = CONVERT(nvarchar(256), p.value) COLLATE Latin1_General_100_BIN2
                ORDER BY d.RowId
            ) AS a
            ORDER BY CONVERT(int, p.[key]), a.RowId
            """).AsAsyncEnumerable();
}
