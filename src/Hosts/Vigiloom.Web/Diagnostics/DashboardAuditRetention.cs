using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.Web.Diagnostics;

internal sealed class DashboardAuditRetention(IDbContextFactory<SchedulingDbContext> contexts)
{
    public async Task<long> CountAsync(DateTimeOffset cutoff, CancellationToken token)
    {
        await using SchedulingDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Database.SqlQuery<long>($"SELECT COUNT_BIG(*) AS [Value] FROM [scheduling].[DashboardAudit] WHERE [OccurredAt] < {cutoff} AND [Result] <> N'started'").SingleAsync(token);
    }

    public async Task<int> DeleteAsync(DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        await using SchedulingDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM [scheduling].[DashboardAudit] WHERE [RowId] IN
            (SELECT TOP ({batchSize}) [RowId] FROM [scheduling].[DashboardAudit]
             WHERE [OccurredAt] < {cutoff} AND [Result] <> N'started' ORDER BY [OccurredAt], [RowId])
            """, token);
    }
}
