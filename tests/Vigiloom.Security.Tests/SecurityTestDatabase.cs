using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Tests;

internal static class SecurityTestDatabase
{
    internal static async Task InitializeAsync(string connection, CancellationToken token)
    {
        DbContextOptions<SecurityAnalysisDbContext> security = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (SecurityAnalysisDbContext db = new(security)) await db.Database.MigrateAsync(token);
        await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
    }
}
