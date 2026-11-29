using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Tests;

internal static class SecurityTestDatabase
{
    internal static async Task InitializeAsync(string connection, CancellationToken token)
    {
        var security = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        var scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (var db = new SecurityAnalysisDbContext(security)) await db.Database.MigrateAsync(token);
        await using (var db = new SchedulingDbContext(scheduling)) await db.Database.MigrateAsync(token);
    }
}
