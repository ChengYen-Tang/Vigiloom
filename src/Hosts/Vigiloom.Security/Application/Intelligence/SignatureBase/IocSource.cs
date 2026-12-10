using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.SignatureBase;

/// <summary>Reads the reviewed original IOC files without asserting that they were matched.</summary>
public sealed class IocSource : IIocSource
{
    private readonly IDbContextFactory<SecurityAnalysisDbContext> contexts;
    private readonly TimeProvider clock;
    public IocSource(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock)
    { this.contexts = contexts; this.clock = clock; }

    public async Task<IocSourceSnapshot> GetActiveAsync(CancellationToken cancellationToken)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Key == "signature-base", cancellationToken);
        if (source is null) return Empty(IocSourceAvailability.Unavailable);
        if (!source.Enabled) return Empty(IocSourceAvailability.Disabled, source.Id);
        IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == source.Id, cancellationToken);
        if (active is null) return Empty(IocSourceAvailability.NoActiveRevision, source.Id);
        if (!Fresh(source)) return Empty(IocSourceAvailability.Stale, source.Id);
        IocAssessment? assessment = await IocSourceEligibility.AssessAsync(db, source.Id, active.RevisionId, cancellationToken);
        if (assessment is null) return Empty(IocSourceAvailability.Unavailable, source.Id);
        if (!Fresh(source)) return Empty(IocSourceAvailability.Stale, source.Id);
        string root = "https://github.com/Neo23x0/signature-base/blob/" + assessment.Commit + "/";
        return new(IocSourceAvailability.Ready, source.Id, active.RevisionId, Convert.ToBase64String(active.Version), assessment.Commit,
            assessment.ManifestSha256, assessment.ValidCount, assessment.UnsupportedCount,
            AttributedFile(root, assessment.Hashes), AttributedFile(root, assessment.Addresses));
    }

    private bool Fresh(IntelligenceSource source)
    {
        DateTimeOffset now = clock.GetUtcNow();
        return source.LastSuccessfulCheckAt is { } last && last <= now && last >= now.AddSeconds(-source.StaleAfterSeconds);
    }

    private static IocSourceSnapshot Empty(IocSourceAvailability status, Guid? sourceId = null) => new(status, sourceId, null, null, null, null, 0, 0);

    private static IocSourceFile AttributedFile(string root, ReviewedIocFile file) =>
        new(file.Path, Convert.ToHexStringLower(file.Digest), root + file.Path, "DRL-1.1", root + "LICENSE", root + "README.md#license", file.Content);
}
