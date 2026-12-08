using Microsoft.EntityFrameworkCore;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Removes terminal Host outbox history using the platform retention setting.</summary>
public sealed class HostWorkRetention(IDbContextFactory<HostMonitoringDbContext> contexts, IHostWorkRetentionDays settings)
{
    public async Task<int> RunAsync(CancellationToken token)
    {
        int days = await settings.GetAsync(token);
        if (days is < 1 or > 3650) throw new InvalidOperationException("Invalid background-work retention setting.");
        int total = 0;
        while (true)
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            DateTimeOffset cutoff = now.AddDays(-days);
            int removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                ;WITH expired AS
                (
                    SELECT TOP (500) * FROM scheduling.Outbox
                    WHERE (State = 2 AND CompletedAt < {cutoff}) OR
                          (State = 3 AND COALESCE(LastAttemptAt, CreatedAt) < {cutoff})
                    ORDER BY COALESCE(CompletedAt, LastAttemptAt, CreatedAt), RowId
                )
                DELETE FROM expired;
                """, token);
            total = checked(total + removed);
            if (removed < 500) return total;
        }
    }
}
