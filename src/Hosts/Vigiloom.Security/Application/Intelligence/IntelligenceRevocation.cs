using Vigiloom.Contracts.Intelligence;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence;


/// <summary>Withdraws a retained revision and invalidates active consumers of the same content.</summary>
public sealed class IntelligenceRevocation(IDbContextFactory<SecurityAnalysisDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, TimeProvider clock)
{
    public async Task<IntelligenceRevocationResult> RevokeAsync(Guid sourceId, Guid revisionId, Guid actorId, CancellationToken token)
    {
        if (sourceId == Guid.Empty || revisionId.Version != 7 || actorId == Guid.Empty) throw new ArgumentException("Invalid identity.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources.FromSqlInterpolated($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .SingleOrDefaultAsync(token);
        if (source is null) return IntelligenceRevocationResult.NotFound;
        Domain.Intelligence.IntelligenceRevision? revision = await db.IntelligenceRevisions.FromSqlInterpolated($"SELECT * FROM [security].[IntelligenceRevisions] WITH (UPDLOCK, HOLDLOCK) WHERE [SourceId] = {sourceId} AND [Id] = {revisionId}")
            .SingleOrDefaultAsync(token);
        if (revision is null) return IntelligenceRevocationResult.NotFound;
        if (revision.Revoked) return IntelligenceRevocationResult.AlreadyRevoked;
        Domain.Intelligence.IntelligenceActivation? active = await db.IntelligenceActivations.SingleOrDefaultAsync(x => x.SourceId == sourceId, token);
        // Advisory snapshots can retain entries from earlier revisions. Invalidate the
        // active token whenever any advisory provenance is revoked; readers recheck eligibility.
        if (active is not null && (source.Key == "github-reviewed" ||
            await db.IntelligenceRevisions.AnyAsync(x => x.SourceId == sourceId && x.Id == active.RevisionId && x.Digest == revision.Digest, token)))
            db.Entry(active).Property(x => x.ActivatedAt).IsModified = true;
        // A withdrawn advisory provenance can invalidate the active base. Schedule a fresh check without
        // allowing the usual interval to delay rebuilding a usable catalog.
        if (source.Key == "github-reviewed") source.LastCheckedAt = null;
        revision.Revoked = true;
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, sourceId, clock.GetUtcNow(), new IntelligenceRevisionRevoked(revisionId)), token);
        await transaction.CommitAsync(token);
        return IntelligenceRevocationResult.Revoked;
    }
}
