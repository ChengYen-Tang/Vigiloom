using Microsoft.EntityFrameworkCore;
using Vigiloom.Operations.Domain.Logs;

namespace Vigiloom.Operations.Persistence;

/// <summary>Fill searchable fields on retained records without rewriting raw evidence.</summary>
public static class HostLogBackfill
{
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
