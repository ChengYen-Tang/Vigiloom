using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.SignatureBase;

/// <summary>Reads the currently reviewed IOC rules for inspection and matching.</summary>
public sealed class IocSource : IIocSource
{
    private readonly IDbContextFactory<SecurityAnalysisDbContext> contexts;
    private readonly TimeProvider clock;
    private CachedReview? cached;
    public IocSource(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock)
    { this.contexts = contexts; this.clock = clock; }

    public Task<IocSourceSnapshot> GetActiveAsync(CancellationToken cancellationToken) => ReadAsync(includeFiles: true, cancellationToken);

    Task<IocSourceSnapshot> IIocSource.GetActiveForMatchingAsync(CancellationToken cancellationToken) =>
        ReadAsync(includeFiles: false, cancellationToken);

    private async Task<IocSourceSnapshot> ReadAsync(bool includeFiles, CancellationToken cancellationToken)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Key == "signature-base", cancellationToken);
        if (source is null) return Empty(IocSourceAvailability.Unavailable);
        if (!source.Enabled) return Empty(IocSourceAvailability.Disabled, source.Id);
        IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == source.Id, cancellationToken);
        if (active is null) return Empty(IocSourceAvailability.NoActiveRevision, source.Id);
        if (!Fresh(source)) return Empty(IocSourceAvailability.Stale, source.Id);
        CachedReview? previous = Volatile.Read(ref cached);
        IocAssessment? assessment = await IocSourceEligibility.AssessAsync(db, source.Id, active.RevisionId, cancellationToken, previous?.Assessment);
        if (assessment is null) return Empty(IocSourceAvailability.Unavailable, source.Id);
        CachedReview reviewed = previous is not null && ReferenceEquals(previous.Assessment, assessment) ? previous : new(assessment);
        Volatile.Write(ref cached, reviewed);
        if (!Fresh(source)) return Empty(IocSourceAvailability.Stale, source.Id);
        string root = "https://github.com/Neo23x0/signature-base/blob/" + assessment.Commit + "/";
        return new(IocSourceAvailability.Ready, source.Id, active.RevisionId, Convert.ToBase64String(active.Version), assessment.Commit,
            assessment.ManifestSha256, assessment.ValidCount, assessment.UnsupportedCount,
            includeFiles ? AttributedFile(root, assessment.Hashes) : null, includeFiles ? AttributedFile(root, assessment.Addresses) : null)
        { Matcher = includeFiles ? null : reviewed.Matcher };
    }

    private bool Fresh(IntelligenceSource source)
    {
        DateTimeOffset now = clock.GetUtcNow();
        return source.LastSuccessfulCheckAt is { } last && last <= now && last >= now.AddSeconds(-source.StaleAfterSeconds);
    }

    private static IocSourceSnapshot Empty(IocSourceAvailability status, Guid? sourceId = null) => new(status, sourceId, null, null, null, null, 0, 0);

    private static IocSourceFile AttributedFile(string root, ReviewedIocFile file) =>
        new(file.Path, Convert.ToHexStringLower(file.Digest), root + file.Path, "DRL-1.1", root + "LICENSE", root + "README.md#license", file.Content.ToArray());

    private sealed class CachedReview(IocAssessment assessment)
    {
        internal IocAssessment Assessment { get; } = assessment;
        internal Lazy<IocMatcher> Matcher { get; } = new(() => new IocMatcher(assessment.Hashes.Content, assessment.Addresses.Content));
    }
}
