using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence;

internal static class IntelligenceRevisionQueries
{
    // Staging and revocation already lock the source row for the transaction. Limit these
    // reads to its digest without retaining an index range lock across unrelated sources.
    internal static IQueryable<IntelligenceRevision> ForLockedSourceDigest(SecurityAnalysisDbContext db, Guid sourceId, byte[] digest) =>
        db.IntelligenceRevisions.FromSql($"""
            SELECT * FROM [security].[IntelligenceRevisions] WITH
                (READCOMMITTEDLOCK, FORCESEEK (IX_IntelligenceRevisions_SourceId_Digest_MappingVersion (SourceId, Digest)))
            WHERE [SourceId] = {sourceId} AND [Digest] = CONVERT(binary(32), {digest})
            """);
}
