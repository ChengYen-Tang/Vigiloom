using Microsoft.EntityFrameworkCore;

namespace Vigiloom.Security.Persistence;

public static class MsrcArtifactBackfill
{
    // Each document commits separately. A restart skips documents already converted.
    public static async Task RunAsync(IDbContextFactory<SecurityAnalysisDbContext> contexts, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        long after = 0;
        while (await db.MsrcArtifacts.Where(x => x.RowId > after && x.OriginalLength == null)
            .OrderBy(x => x.RowId).Select(x => (long?)x.RowId).FirstOrDefaultAsync(token) is long id)
        {
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @raw varbinary(max), @packed varbinary(max);
                SELECT @raw = Content FROM security.MsrcArtifacts WHERE RowId = {id} AND OriginalLength IS NULL;
                SET @packed = COMPRESS(@raw);
                IF DATALENGTH(@packed) < DATALENGTH(@raw)
                    UPDATE security.MsrcArtifacts SET OriginalLength = DATALENGTH(@raw), Content = @packed
                    WHERE RowId = {id} AND OriginalLength IS NULL AND Digest = HASHBYTES('SHA2_256', @raw);
                """, token);
            after = id;
        }
    }
}
