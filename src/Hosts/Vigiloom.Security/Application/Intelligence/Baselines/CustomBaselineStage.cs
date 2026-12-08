using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.Baselines;


/// <summary>Stages administrator-authored checks; publication remains a separate audited action.</summary>
public sealed class CustomBaselineStage(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock)
{
    public async Task<CustomBaselineStageResult> SaveAsync(Guid? sourceId, string? expectedVersion, BaselineCheck input, Guid actorId, CancellationToken token)
    {
        if (actorId == Guid.Empty || input is null) return new(CustomBaselineStageStatus.Invalid);
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        IntelligenceSource source;
        if (sourceId is { } id)
        {
            IntelligenceSource? existing = await db.IntelligenceSources.FromSqlInterpolated($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);
            if (existing is null || !BaselineEligibility.IsCustomKey(existing.Key, existing.Id)) return new(CustomBaselineStageStatus.NotFound);
            if (expectedVersion != Convert.ToBase64String(existing.Version)) return new(CustomBaselineStageStatus.Conflict);
            source = existing;
        }
        else
        {
            if (await db.IntelligenceSources.CountAsync(x => x.Key.StartsWith(BaselineSources.LocalPrefix), token) >= 98)
                return new(CustomBaselineStageStatus.LimitReached);
            source = new IntelligenceSource { Key = "pending", Enabled = true };
            source.Key = $"{BaselineSources.LocalPrefix}{source.Id:D}";
        }
        BaselineCheck? check = input with { Id = $"{CustomBaselineCheck.Prefix}{source.Id:D}" };
        if (!CustomBaselineCheck.IsValid(check)) return new(CustomBaselineStageStatus.Invalid);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(check);
        byte[] digest = SHA256.HashData(bytes);
        IntelligenceRevision? existingRevision = sourceId is null ? null : await db.IntelligenceRevisions.SingleOrDefaultAsync(
            x => x.SourceId == source.Id && x.Digest == digest && x.MappingVersion == BaselineEligibility.CustomMapping, token);
        if (existingRevision is { Revoked: true }) return new(CustomBaselineStageStatus.Revoked);
        if (existingRevision is not null) return new(CustomBaselineStageStatus.Unchanged, source.Id, existingRevision.Id);
        IntelligenceRevision revision = new()
        {
            SourceId = source.Id, UpstreamVersion = Guid.CreateVersion7().ToString("D"), RetrievedAt = clock.GetUtcNow().ToUniversalTime(),
            Artifact = bytes, Digest = digest, SchemaVersion = BaselineDefinitions.Schema, MappingVersion = BaselineEligibility.CustomMapping,
            LicenseEvidence = $"Locally configured; {check.License}", RecordCount = 1, Normalized = true
        };
        if (sourceId is null) db.IntelligenceSources.Add(source);
        db.IntelligenceRevisions.Add(revision);
        source.LastObservedRevisionId = revision.Id;
        source.LastSuccessfulCheckAt = revision.RetrievedAt;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return new(CustomBaselineStageStatus.Staged, source.Id, revision.Id);
    }

    public async Task<BaselineCheck?> ReadAsync(Guid sourceId, Guid revisionId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sourceId, token);
        if (source is null || !BaselineEligibility.IsCustomKey(source.Key, source.Id)) return null;
        IntelligenceRevision? revision = await db.IntelligenceRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == revisionId && x.SourceId == sourceId, token);
        return revision is null ? null : BaselineEligibility.ReadCustom(revision, sourceId);
    }

    public async Task<CustomBaselineDraft?> ReadDraftAsync(Guid sourceId, Guid revisionId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sourceId, token);
        if (source is null || !BaselineEligibility.IsCustomKey(source.Key, source.Id)) return null;
        IntelligenceRevision? revision = await db.IntelligenceRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == revisionId && x.SourceId == sourceId, token);
        BaselineCheck? check = revision is null ? null : BaselineEligibility.ReadCustom(revision, sourceId);
        return check is null ? null : new(check, Convert.ToBase64String(source.Version));
    }

    public async Task<IReadOnlyDictionary<Guid, BaselineCheck>> ReadVersionsAsync(Guid sourceId, IReadOnlyList<Guid> revisionIds, CancellationToken token)
    {
        if (revisionIds.Count == 0) return new Dictionary<Guid, BaselineCheck>();
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sourceId, token);
        if (source is null || !BaselineEligibility.IsCustomKey(source.Key, source.Id)) return new Dictionary<Guid, BaselineCheck>();
        IntelligenceRevision[] revisions = await db.IntelligenceRevisions.AsNoTracking().Where(x => x.SourceId == sourceId && revisionIds.Contains(x.Id)).ToArrayAsync(token);
        return revisions.Select(x => (x.Id, Check: BaselineEligibility.ReadCustom(x, sourceId)))
            .Where(x => x.Check is not null).ToDictionary(x => x.Id, x => x.Check!);
    }

    public async Task<int> SourcePageAsync(Guid sourceId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = await db.IntelligenceSources.AsNoTracking().OrderBy(x => x.Key).Select(x => x.Id).ToArrayAsync(token);
        int index = Array.IndexOf(ids, sourceId);
        return index < 0 ? 1 : index / 50 + 1;
    }
}
