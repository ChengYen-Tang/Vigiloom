using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.HostMonitoring.Tests;

internal static class HostTestDatabase
{
    internal static async Task InitializeAsync(string connection, CancellationToken token)
    {
        DbContextOptions<HostMonitoringDbContext> host = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
        DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (HostMonitoringDbContext db = new(host)) await db.Database.MigrateAsync(token);
        await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
        await HostMonitoringDataMigration.InitializeFreshAsync(new PooledDbContextFactory<HostMonitoringDbContext>(host), token);
    }
}
