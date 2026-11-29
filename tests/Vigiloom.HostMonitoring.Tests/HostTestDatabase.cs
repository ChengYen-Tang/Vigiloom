using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.HostMonitoring.Tests;

internal static class HostTestDatabase
{
    internal static async Task InitializeAsync(string connection, CancellationToken token)
    {
        var host = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
        var scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (var db = new HostMonitoringDbContext(host)) await db.Database.MigrateAsync(token);
        await using (var db = new SchedulingDbContext(scheduling)) await db.Database.MigrateAsync(token);
        await HostMonitoringDataMigration.InitializeFreshAsync(new PooledDbContextFactory<HostMonitoringDbContext>(host), token);
    }
}
