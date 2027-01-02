using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal enum MsrcCandidateStatus { Ready, Unavailable, Changed, TooLarge }
internal sealed record MsrcCandidate(string DocumentId, MsrcDocument Document, MsrcAdvisory Advisory);
internal sealed record MsrcCandidateResult(MsrcCandidateStatus Status, IReadOnlyList<MsrcCandidate> Items, Guid? SourceId = null,
    Guid? RevisionId = null, byte[]? SourceVersion = null, byte[]? ActivationVersion = null);

/// <summary>Finds candidate vendor documents for known CVEs; a missing candidate never establishes safety.</summary>
internal sealed class MsrcCandidateLookup(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock, bool productEvaluation = false)
{
    private const int MaximumCves = 200;
    private const int MaximumDocuments = 256;
    private readonly int maximumBytes = (productEvaluation ? 96 : 32) * 1024 * 1024;
    private sealed record DocumentReference(string DocumentId, byte[] Digest, int? Length);
    // Reuse verified, immutable documents only across consecutive pages of one host evaluation.
    private readonly Dictionary<string, MsrcDocument>? previousPage = productEvaluation ? new(StringComparer.Ordinal) : null;
    private const int MaximumCandidates = 20_000;

    internal void ClearPage() => previousPage?.Clear();

    internal async Task<MsrcCandidateResult> FindAsync(Guid sourceId, Guid revisionId, IReadOnlyCollection<string> cves, CancellationToken token,
        MsrcUpdateSummary? summary = null, string? overviewFor = null)
    {
        if (sourceId.Version != 7 || revisionId.Version != 7 || cves.Count > MaximumCves ||
            cves.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 64 || TextValidation.ContainsControl(x))) throw new ArgumentException("Invalid MSRC candidate request.");
        HashSet<string> requested = cves.ToHashSet(StringComparer.Ordinal);
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sourceId && x.Key == MsrcSnapshotStage.SourceKey, token);
        Domain.Intelligence.IntelligenceActivation? activation = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == sourceId, token);
        if (source is null || !source.Enabled || activation?.RevisionId != revisionId || source.LastObservedRevisionId != revisionId ||
            !Fresh(source.LastSuccessfulCheckAt, source.StaleAfterSeconds) ||
            !await MsrcRevisionEligibility.IsPublishableAsync(db, sourceId, revisionId, token)) return new(MsrcCandidateStatus.Unavailable, []);
        string[] ids = requested.ToArray();
        // Keep the page in one SQL parameter. Expanding the IN list can cause one seek per CVE per document.
        DocumentReference[] documents = ids.Length == 0 ? [] : await (from index in db.MsrcCveIndexes.AsNoTracking()
            join document in db.MsrcDocuments.AsNoTracking() on index.Digest equals document.Digest
            where document.RevisionId == revisionId && EF.Parameter(ids).Contains(index.Cve)
            select new { document.DocumentId, document.Digest }).Distinct().OrderBy(x => x.DocumentId)
            .Take(MaximumDocuments + 1)
            .Select(x => new DocumentReference(x.DocumentId, x.Digest, db.MsrcArtifacts
                .Where(a => a.Digest == x.Digest).Select(a => a.OriginalLength ?? (int?)a.Content.Length).FirstOrDefault()))
            .ToArrayAsync(token);
        if (documents.Any(x => x.Length is null)) return new(MsrcCandidateStatus.Unavailable, []);
        // Full candidates retain the document graph. The update view projects one verified
        // document at a time and retains only bounded, per-CVE fields.
        if (documents.Length > MaximumDocuments || summary is null && documents.Sum(x => (long)x.Length!.Value) > maximumBytes)
            return new(MsrcCandidateStatus.TooLarge, []);
        if (previousPage is { Count: > 0 } && documents.Length > 0)
        {
            HashSet<string> needed = documents.Select(x => Convert.ToHexString(x.Digest)).ToHashSet(StringComparer.Ordinal);
            foreach (string digest in previousPage.Keys)
                if (!needed.Contains(digest)) previousPage.Remove(digest);
        }
        List<MsrcCandidate> matches = new();
        int candidateCount = 0;
        foreach (DocumentReference entry in documents)
        {
            token.ThrowIfCancellationRequested();
            string key = Convert.ToHexString(entry.Digest);
            if (previousPage is null || !previousPage.TryGetValue(key, out MsrcDocument? parsed))
            {
                byte[]? content = await ReadContentAsync(db, entry, token);
                if (content is null || !SHA256.HashData(content).AsSpan().SequenceEqual(entry.Digest))
                    return new(MsrcCandidateStatus.Unavailable, []);
                try { parsed = MsrcCvrfReader.Read(content, MsrcSnapshotStage.MaximumDocumentBytes, IntelligencePolicyLimits.MsrcMaximumRecords, overviewFor); }
                catch (InvalidDataException) { return new(MsrcCandidateStatus.Unavailable, []); }
                previousPage?.Add(key, parsed);
            }
            if (parsed.Id != entry.DocumentId) return new(MsrcCandidateStatus.Unavailable, []);
            foreach (MsrcAdvisory? advisory in parsed.Advisories)
                if (requested.Contains(advisory.Cve))
                {
                    if (++candidateCount > MaximumCandidates) return new(MsrcCandidateStatus.TooLarge, []);
                    MsrcCandidate candidate = new(entry.DocumentId, parsed, advisory);
                    if (summary is null) matches.Add(candidate);
                    else summary.Add(candidate);
                }
        }
        Domain.Intelligence.IntelligenceSource? latestSource = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sourceId, token);
        Domain.Intelligence.IntelligenceActivation? latestActivation = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == sourceId, token);
        if (latestSource is null || !latestSource.Enabled || !latestSource.Version.AsSpan().SequenceEqual(source.Version) ||
            latestSource.LastObservedRevisionId != revisionId || !Fresh(latestSource.LastSuccessfulCheckAt, latestSource.StaleAfterSeconds) ||
            latestActivation is null || latestActivation.RevisionId != revisionId || !latestActivation.Version.AsSpan().SequenceEqual(activation.Version) ||
            !await MsrcRevisionEligibility.IsPublishableAsync(db, sourceId, revisionId, token)) return new(MsrcCandidateStatus.Changed, []);
        if (!Fresh(latestSource.LastSuccessfulCheckAt, latestSource.StaleAfterSeconds)) return new(MsrcCandidateStatus.Changed, []);
        return new(MsrcCandidateStatus.Ready, matches, sourceId, revisionId, source.Version, activation.Version);
    }

    // Stream large documents into the one buffer needed by the parser. Recheck the projected
    // length in the read itself so a changed row cannot exceed the page's byte budget.
    private static async Task<byte[]?> ReadContentAsync(SecurityAnalysisDbContext db, DocumentReference entry, CancellationToken token)
    {
        if (entry.Length is not int length || length is <= 0 or > MsrcSnapshotStage.MaximumDocumentBytes) return null;
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await using SqlCommand command = new("""
                SELECT [OriginalLength], [Content] FROM [security].[MsrcArtifacts]
                WHERE [Digest] = @digest AND COALESCE([OriginalLength], DATALENGTH([Content])) = @length
                """, (SqlConnection)db.Database.GetDbConnection());
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
            command.Parameters.Add("@digest", SqlDbType.Binary, 32).Value = entry.Digest;
            command.Parameters.Add("@length", SqlDbType.Int).Value = length;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, token);
            if (!await reader.ReadAsync(token)) return null;
            bool compressed = !reader.IsDBNull(0);
            await using Stream stream = reader.GetStream(1);
            if (compressed) return await MsrcArtifact.ExpandAsync(stream, length, token);
            byte[] content = new byte[length];
            await stream.ReadExactlyAsync(content, token);
            return content;
        }
        catch (InvalidDataException) { return null; }
        catch (EndOfStreamException) { return null; }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    internal async Task<bool> IsCurrentAsync(MsrcCandidateResult result, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        bool current = await IsCurrentAsync(db, result, token);
        await transaction.CommitAsync(token);
        return current;
    }

    // Caller owns the transaction; acquire the source lock before any Agent inventory lock.
    internal async Task<bool> IsCurrentAsync(SecurityAnalysisDbContext db, MsrcCandidateResult result, CancellationToken token)
    {
        if (result is not { Status: MsrcCandidateStatus.Ready, SourceId: { } sourceId, RevisionId: { } revisionId,
            SourceVersion: { Length: 8 } sourceVersion, ActivationVersion: { Length: 8 } activationVersion }) return false;
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources.FromSql($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .AsNoTracking().SingleOrDefaultAsync(token);
        Domain.Intelligence.IntelligenceActivation? activation = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == sourceId, token);
        bool current = source is { Enabled: true, Key: MsrcSnapshotStage.SourceKey } && source.Version.AsSpan().SequenceEqual(sourceVersion) && source.LastObservedRevisionId == revisionId &&
            activation is not null && activation.RevisionId == revisionId && activation.Version.AsSpan().SequenceEqual(activationVersion) &&
            await MsrcRevisionEligibility.IsPublishableAsync(db, sourceId, revisionId, token) && Fresh(source.LastSuccessfulCheckAt, source.StaleAfterSeconds);
        return current;
    }

    private bool Fresh(DateTimeOffset? last, int seconds)
    {
        DateTimeOffset now = clock.GetUtcNow();
        return last is { } value && seconds > 0 && value <= now && value >= now.AddSeconds(-seconds);
    }
}
