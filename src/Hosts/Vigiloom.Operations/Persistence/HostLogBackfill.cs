using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.HostLogs;

namespace Vigiloom.Operations.Persistence;

/// <summary>Fill searchable fields on retained records without rewriting raw evidence.</summary>
public static class HostLogBackfill
{
    public static async Task ConvertTimelineAsync(IDbContextFactory<CentralLogsDbContext> contexts, bool restore, CancellationToken token)
    {
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(15));
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @restore bit = {restore}, @last bigint = 0, @end bigint = (SELECT MAX(RowId) FROM operations.TimelineRecords);
            WHILE @last < @end
            BEGIN
                DECLARE @next bigint = (SELECT MAX(RowId) FROM
                    (SELECT TOP (1000) RowId FROM operations.TimelineRecords WHERE RowId > @last AND RowId <= @end ORDER BY RowId) r);
                UPDATE t SET Link = CASE WHEN @restore = 1 THEN original.Url ELSE N'' END,
                    Evidence = CASE WHEN @restore = 1 AND DATALENGTH(t.Evidence) = 0 THEN COALESCE(h.Summary, N'')
                        WHEN @restore = 0 AND h.GapReason IS NULL AND CONVERT(varbinary(max),t.Evidence) = CONVERT(varbinary(max),h.Summary)
                        THEN N'' ELSE t.Evidence END
                FROM operations.TimelineRecords t
                INNER LOOP JOIN logs.HostLogs h ON h.RowId = t.LocalLogRowId
                CROSS APPLY (VALUES (CONCAT(N'/devices/', LOWER(CONVERT(nvarchar(36), t.ResourceId)), N'/host-logs/',
                    LOWER(CONVERT(nvarchar(36), h.AgentId)), N'/', LOWER(CONVERT(nvarchar(36), h.MessageId))))) original(Url)
                WHERE t.RowId > @last AND t.RowId <= @next AND t.Source = 'host-log'
                    AND ((@restore = 1 AND DATALENGTH(t.Link) = 0)
                        OR (@restore = 0 AND CONVERT(varbinary(max),t.Link) = CONVERT(varbinary(max),original.Url)
                            AND (DATALENGTH(t.Evidence) > 0 OR COALESCE(DATALENGTH(h.Summary), 0) = 0)));
                SET @last = @next;
            END
            """, token);
    }

    // Run explicitly after deploying readers that understand both formats.
    public static async Task CompactAsync(IDbContextFactory<CentralLogsDbContext> contexts, CancellationToken token)
    {
        long after = 0;
        long converted = 0;
        while (true)
        {
            await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
            HostLog[] rows = await db.HostLogs.AsNoTracking()
                .Where(x => x.RowId > after && x.EventValues == null && x.GapReason == null && x.Content.Length > 0)
                .OrderBy(x => x.RowId).Take(512).ToArrayAsync(token);
            if (rows.Length == 0) break;
            after = rows[^1].RowId;
            string[] originals = rows.Select(x => x.Content).ToArray();
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            await HostLogStorage.PackAsync(db, rows, token);
            await db.SaveChangesAsync(token);
            for (int i = 0; i < rows.Length; i++)
                if (rows[i].OriginalContent != originals[i])
                    throw new InvalidDataException("Host log failed lossless conversion.");

            string batch = JsonSerializer.Serialize(rows.Where(x => x.EventValues != null)
                .Select(x => new { x.RowId, LayoutId = x.Layout?.RowId, x.EventValues }));
            converted += await db.Database.ExecuteSqlAsync($"""
                UPDATE h SET LayoutId = b.LayoutId, EventValues = b.EventValues, Content = N''
                FROM OPENJSON({batch}) WITH (RowId bigint, LayoutId bigint, EventValues nvarchar(max)) b
                INNER LOOP JOIN logs.HostLogs h ON h.RowId = b.RowId
                WHERE h.EventValues IS NULL;
                """, token);
            await transaction.CommitAsync(token);
        }
        Console.WriteLine($"Compacted {converted} host logs.");
    }

    public static async Task RunAsync(IDbContextFactory<CentralLogsDbContext> contexts, CancellationToken token)
    {
        long after = 0;
        while (true)
        {
            await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
            HostLog[] rows = await db.HostLogs.AsTracking().Include(x => x.Layout).Where(x => x.RowId > after && x.Summary == null)
                .OrderBy(x => x.RowId).Take(256).ToArrayAsync(token);
            if (rows.Length == 0) return;
            foreach (HostLog row in rows) row.Describe();
            await db.SaveChangesAsync(token);
            after = rows[^1].RowId;
        }
    }
}
