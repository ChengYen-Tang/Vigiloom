using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Application.Intelligence.Sigma;
using Vigiloom.Security.Application.Intelligence.SignatureBase;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Retention;

/// <summary>Removes unused intelligence contents while keeping revision and activation metadata.</summary>
internal static class IntelligenceContentRetention
{
    private static readonly byte[] EmptyArtifact = [];
    internal static IQueryable<IntelligenceRevision> Unreferenced(SecurityAnalysisDbContext db, DateTimeOffset cutoff, Guid[] protectedPrevious) =>
        from revision in db.IntelligenceRevisions
        join source in db.IntelligenceSources on revision.SourceId equals source.Id
        join active in db.IntelligenceActivations on source.Id equals active.SourceId
        where revision.RetrievedAt < cutoff && !revision.Revoked && (revision.Normalized || revision.ContentPurgedAt != null) &&
            revision.Id != active.RevisionId && revision.Id != source.LastObservedRevisionId &&
            !protectedPrevious.Contains(revision.Id) &&
            !db.IntelligenceCaches.Any(x => x.SourceId == source.Id && x.RevisionId == revision.Id) &&
            !db.OfflineImports.Any(x => x.RevisionId == revision.Id) &&
            !db.SigmaRuleTests.Any(x => x.RevisionId == revision.Id) && !db.IocDetections.Any(x => x.RevisionId == revision.Id) &&
            !db.BaselineObservations.Any(x => x.RevisionId == revision.Id) &&
            !db.VulnerabilityFindings.Any(x => x.LastRevisionId == revision.Id) && !db.VulnerabilityEvaluations.Any(x => x.RevisionId == revision.Id) &&
            !db.VulnerabilityCoverage.Any(x => x.RevisionId == revision.Id) && !db.VulnerabilityRuns.Any(x => x.RevisionId == revision.Id) &&
            revision.Id != db.IntelligenceRevisions.Where(x => x.SourceId == source.Id && x.ContentPurgedAt == null)
                .OrderByDescending(x => x.RetrievedAt).ThenByDescending(x => x.RowId).Select(x => (Guid?)x.Id).FirstOrDefault()
        select revision;

    private static IQueryable<IntelligenceRevision> Candidates(SecurityAnalysisDbContext db, DateTimeOffset cutoff, Guid[] protectedPrevious) =>
        from revision in Unreferenced(db, cutoff, protectedPrevious)
        join source in db.IntelligenceSources on revision.SourceId equals source.Id
        where (source.Key == "sigmahq-rules" || source.Key == "signature-base" || source.Key == "cisa-kev" || source.Key == "first-epss" || source.Key.StartsWith("fedora-") || source.Key == "debian-security" || source.Key == "ubuntu-osv" || source.Key == "msrc-cvrf") &&
            ((source.Key == "ubuntu-osv" || source.Key == "msrc-cvrf") ? revision.Normalized && revision.Artifact != EmptyArtifact :
                revision.ContentPurgedAt == null || db.SigmaRules.Any(x => x.RevisionId == revision.Id) || db.SignatureFiles.Any(x => x.RevisionId == revision.Id) || db.KevRecords.Any(x => x.RevisionId == revision.Id) || db.EpssScores.Any(x => x.RevisionId == revision.Id) || db.DebianAdvisories.Any(x => x.RevisionId == revision.Id))
        select revision;

    public static async Task<long> CountAsync(SecurityAnalysisDbContext db, DateTimeOffset cutoff, CancellationToken token)
    {
        Guid[] protectedPrevious = await ProtectedPreviousAsync(db, token);
        IQueryable<IntelligenceRevision> revisions = Candidates(db, cutoff, protectedPrevious);
        return await revisions.LongCountAsync(x => x.ContentPurgedAt == null, token) +
            await db.SigmaRules.LongCountAsync(x => revisions.Any(r => r.Id == x.RevisionId), token) +
            await db.KevRecords.LongCountAsync(x => revisions.Any(r => r.Id == x.RevisionId), token) +
            await db.EpssScores.LongCountAsync(x => revisions.Any(r => r.Id == x.RevisionId), token) +
            await db.DebianAdvisories.LongCountAsync(x => revisions.Any(r => r.Id == x.RevisionId), token) +
            await db.SignatureFiles.LongCountAsync(x => revisions.Any(r => r.Id == x.RevisionId), token) +
            await db.IocEntries.LongCountAsync(x => db.SignatureFiles.Any(f => f.RowId == x.SignatureFileRowId && revisions.Any(r => r.Id == f.RevisionId)), token);
    }

    public static async Task<int> DeleteBatchAsync(SecurityAnalysisDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        Guid[]? protectedPrevious = await ProtectedPreviousAsync(db, token);
        var candidate = await Candidates(db, cutoff, protectedPrevious).OrderBy(x => x.RetrievedAt).ThenBy(x => x.RowId)
            .Select(x => new { x.Id, x.SourceId }).FirstOrDefaultAsync(token);
        if (candidate is null) return 0;
        IntelligenceSource source = await db.IntelligenceSources.FromSql($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {candidate.SourceId}")
            .AsNoTracking().SingleAsync(token);
        protectedPrevious = await ProtectedPreviousAsync(db, token, candidate.SourceId);
        IntelligenceRevision? revision = await Candidates(db, cutoff, protectedPrevious).SingleOrDefaultAsync(x => x.Id == candidate.Id, token);
        if (revision is null) return 0;
        if (source.Key is "ubuntu-osv" or "msrc-cvrf")
        {
            // Normalized documents and withdrawal evidence remain available; only the redundant original archive is removed.
            revision.Artifact = [];
            await db.SaveChangesAsync(token);
            return 1;
        }
        int removed = 0;
        if (revision.ContentPurgedAt is null)
        {
            revision.ContentPurgedAt = DateTimeOffset.UtcNow;
            revision.Normalized = false;
            if (await db.IntelligenceSources.AnyAsync(x => x.Id == revision.SourceId && (x.Key == "cisa-kev" || x.Key == "first-epss" || x.Key == "debian-security" || x.Key.StartsWith("fedora-")), token)) revision.Artifact = [];
            await db.SaveChangesAsync(token);
            removed++;
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.IocEntries.Where(x => db.SignatureFiles.Any(f => f.RowId == x.SignatureFileRowId && f.RevisionId == revision.Id))
                .OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.IocEntries.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.SignatureFiles.Where(x => x.RevisionId == revision.Id && !db.IocEntries.Any(i => i.SignatureFileRowId == x.RowId))
                .OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.SignatureFiles.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.SigmaRules.Where(x => x.RevisionId == revision.Id).OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.SigmaRules.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.KevRecords.Where(x => x.RevisionId == revision.Id).OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.KevRecords.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.EpssScores.Where(x => x.RevisionId == revision.Id).OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.EpssScores.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            IQueryable<long> ids = db.DebianAdvisories.Where(x => x.RevisionId == revision.Id).OrderBy(x => x.RowId).Select(x => x.RowId).Take(batchSize - removed);
            removed += await db.DebianAdvisories.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token);
        }
        return removed;
    }

    internal static async Task<Guid[]> ProtectedPreviousAsync(SecurityAnalysisDbContext db, CancellationToken token, Guid? sourceId = null)
    {
        var sources = await (from source in db.IntelligenceSources.AsNoTracking()
            join active in db.IntelligenceActivations.AsNoTracking() on source.Id equals active.SourceId
            where (sourceId == null || source.Id == sourceId) && (source.Key == "sigmahq-rules" || source.Key == "signature-base" || source.Key == "cisa-kev" || source.Key == "first-epss" || source.Key.StartsWith("fedora-") || source.Key == "debian-security" || source.Key == "ubuntu-osv" || source.Key == "msrc-cvrf" || source.Key == "github-reviewed")
            select new { Source = source, active.RevisionId }).ToArrayAsync(token);
        List<Guid> result = new(sources.Length);
        foreach (var source in sources)
        {
            Guid[] versions = await (from activation in db.IntelligenceActivationEvents.AsNoTracking()
                join revision in db.IntelligenceRevisions.AsNoTracking() on activation.RevisionId equals revision.Id
                where activation.SourceId == source.Source.Id && revision.Id != source.RevisionId && !revision.Revoked && revision.Normalized && revision.ContentPurgedAt == null
                orderby activation.OccurredAt descending, activation.RowId descending
                select revision.Id).ToArrayAsync(token);
            foreach (Guid revisionId in versions.Distinct())
            {
                bool usable = source.Source.Key switch
                {
                    "sigmahq-rules" => await SigmaRevisionEligibility.IncludedCountAsync(db, source.Source.Id, revisionId, token) is not null,
                    "signature-base" => await IocSourceEligibility.IsEligibleAsync(db, source.Source.Id, revisionId, token),
                    "first-epss" => await EpssUsableAsync(db, source.Source, revisionId, token),
                    string key when key.StartsWith("fedora-", StringComparison.Ordinal) =>
                        await Vulnerabilities.Fedora.FedoraRevision.EligibleAsync(db, source.Source.Id, revisionId, token),
                    "debian-security" => await DebianUsableAsync(db, source.Source, revisionId, token),
                    "ubuntu-osv" => await VendorUsableAsync(db, source.Source, revisionId, token) && await UbuntuRevisionEligibility.PreservesPublishedWithdrawalsAsync(db, source.Source.Id, revisionId, token),
                    "msrc-cvrf" => await VendorUsableAsync(db, source.Source, revisionId, token),
                    "github-reviewed" => await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Source.Id, revisionId, token),
                    _ => await KevUsableAsync(db, source.Source, revisionId, token)
                };
                if (!usable) continue;
                result.Add(revisionId);
                break;
            }
        }
        return result.ToArray();
    }

    private static async Task<bool> KevUsableAsync(SecurityAnalysisDbContext db, IntelligenceSource source, Guid revisionId, CancellationToken token)
    {
        IntelligenceRevision? revision = await db.IntelligenceRevisions.AsNoTracking().SingleAsync(x => x.Id == revisionId, token);
        bool offline = revision.MappingVersion == KevUpdate.OfflineMappingVersion;
        return revision.SchemaVersion == KevCatalogValidator.SchemaRevision &&
            (offline ? revision.LicenseEvidence == KevUpdate.OfflineLicenseEvidence : revision.MappingVersion == KevUpdate.MappingVersion && revision.LicenseEvidence == KevUpdate.LicenseEvidence) &&
            !await db.IntelligenceRevisions.AnyAsync(x => x.SourceId == source.Id && x.Digest == revision.Digest && x.Revoked, token);
    }

    private static async Task<bool> EpssUsableAsync(SecurityAnalysisDbContext db, IntelligenceSource source, Guid revisionId, CancellationToken token)
    {
        // Normalized is set only after the complete snapshot has been validated and committed;
        // retention clears it before deleting any scores. Avoid rescanning an entire snapshot per batch.
        var revision = await db.IntelligenceRevisions.AsNoTracking().Where(x => x.Id == revisionId)
            .Select(x => new { x.SchemaVersion, x.MappingVersion, x.LicenseEvidence, x.RecordCount, x.ReleasedAt, x.Digest }).SingleAsync(token);
        return revision.SchemaVersion == EpssSnapshotStage.Schema && revision.MappingVersion == EpssSnapshotStage.Mapping &&
            revision.LicenseEvidence == EpssRefresh.LicenseEvidence && revision.RecordCount > 0 && revision.ReleasedAt is not null &&
            !await db.IntelligenceRevisions.AnyAsync(x => x.SourceId == source.Id && x.Digest == revision.Digest && x.Revoked, token);
    }

    private static async Task<bool> DebianUsableAsync(SecurityAnalysisDbContext db, IntelligenceSource source, Guid revisionId, CancellationToken token)
    {
        // The complete index is committed before Normalized is set, and cleanup clears it first.
        var revision = await db.IntelligenceRevisions.AsNoTracking().Where(x => x.Id == revisionId)
            .Select(x => new { x.SchemaVersion, x.MappingVersion, x.LicenseEvidence, x.RecordCount, x.Digest }).SingleAsync(token);
        return revision.SchemaVersion == DebianRevisionStage.SchemaVersion && revision.MappingVersion == DebianRevisionStage.MappingVersion &&
            revision.LicenseEvidence == DebianRefresh.LicenseEvidence && revision.RecordCount > 0 &&
            !await db.IntelligenceRevisions.AnyAsync(x => x.SourceId == source.Id && x.Digest == revision.Digest && x.Revoked, token);
    }

    private static async Task<bool> VendorUsableAsync(SecurityAnalysisDbContext db, IntelligenceSource source, Guid revisionId, CancellationToken token)
    {
        // A completed stage commits its complete index before setting Normalized; cleanup clears it first.
        var revision = await db.IntelligenceRevisions.AsNoTracking().Where(x => x.Id == revisionId)
            .Select(x => new { x.SchemaVersion, x.MappingVersion, x.LicenseEvidence, x.RecordCount, x.Digest }).SingleAsync(token);
        bool ubuntu = source.Key == "ubuntu-osv";
        return revision.SchemaVersion == (ubuntu ? UbuntuRevisionStage.SchemaVersion : MsrcSnapshotStage.Schema) &&
            revision.MappingVersion == (ubuntu ? UbuntuRevisionStage.MappingVersion : MsrcSnapshotStage.Mapping) &&
            revision.LicenseEvidence == (ubuntu ? UbuntuRevisionStage.LicenseEvidence : MsrcRefresh.LicenseEvidence) && revision.RecordCount > 0 &&
            !await db.IntelligenceRevisions.AnyAsync(x => x.SourceId == source.Id && x.Digest == revision.Digest && x.Revoked, token);
    }
}
