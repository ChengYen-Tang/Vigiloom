using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Checks indexed revision integrity; it does not assert host applicability or complete CVE coverage.</summary>
internal static class MsrcRevisionEligibility
{
    private sealed record Revision(bool Revoked, bool Normalized, string MappingVersion, string SchemaVersion,
        string LicenseEvidence, int RecordCount);

    // Compare each document separately. A correlated Count != expected in LINQ also counts again for IS NULL.
    internal static async Task<bool> HasProductIndexAsync(SecurityAnalysisDbContext db, Guid revisionId, CancellationToken token) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT CAST(COALESCE(MIN(CASE WHEN a.IndexedProductCount = c.Actual THEN 1 ELSE 0 END), 1) AS bit) AS [Value]
            FROM [security].[MsrcDocuments] d
            JOIN [security].[MsrcArtifacts] a ON a.Digest = d.Digest
            CROSS APPLY (SELECT COUNT(*) AS Actual FROM [security].[MsrcProductIndexes] i WHERE i.Digest = d.Digest) c
            WHERE d.RevisionId = {revisionId}
            """).SingleAsync(token);

    internal static async Task<bool> IsPublishableAsync(SecurityAnalysisDbContext db, Guid sourceId, Guid revisionId, CancellationToken token) =>
        await AssociationCountAsync(db, sourceId, revisionId, token) is not null;

    internal static async Task<int?> AssociationCountAsync(SecurityAnalysisDbContext db, Guid sourceId, Guid revisionId, CancellationToken token)
    {
        Revision? revision = await db.IntelligenceRevisions.Where(x => x.SourceId == sourceId && x.Id == revisionId)
            .Select(x => new Revision(db.IntelligenceRevisions.Any(r => r.SourceId == sourceId && r.Digest == x.Digest && r.Revoked),
                x.Normalized, x.MappingVersion, x.SchemaVersion, x.LicenseEvidence, x.RecordCount))
            .SingleOrDefaultAsync(token);
        if (revision is null || revision.Revoked || !revision.Normalized || revision.RecordCount <= 0 ||
            revision.MappingVersion != MsrcSnapshotStage.Mapping || revision.SchemaVersion != MsrcSnapshotStage.Schema ||
            revision.LicenseEvidence != MsrcRefresh.LicenseEvidence) return null;
        return await db.Database.SqlQuery<int?>($"""
            SELECT SUM(a.IndexedCveCount) AS [Value]
            FROM [security].[MsrcDocuments] d
            JOIN [security].[MsrcArtifacts] a ON a.Digest = d.Digest
            CROSS APPLY (SELECT COUNT(*) AS Actual FROM [security].[MsrcCveIndexes] i WHERE i.Digest = d.Digest) c
            WHERE d.RevisionId = {revisionId}
            HAVING COUNT(*) = {revision.RecordCount} AND MIN(CASE WHEN a.IndexedCveCount = c.Actual THEN 1 ELSE 0 END) = 1
            """).SingleOrDefaultAsync(token);
    }
}
