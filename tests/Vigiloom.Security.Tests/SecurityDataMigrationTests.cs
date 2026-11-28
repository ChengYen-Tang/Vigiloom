using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityDataMigrationTests(TestContext context)
{
    [TestMethod]
    public Task CopiesReceiptsForDedicatedOrSharedSources() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), (source, token) =>
            SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), (dedicated, inner) =>
                SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (shared, ct) =>
                {
                    await InitializeAsync(source.ConnectionString, ct);
                    await InitializeAsync(dedicated.ConnectionString, ct);
                    await InitializeAsync(shared.ConnectionString, ct);
                    var options = SecurityOptions(source.ConnectionString);
                    await using (var db = new SecurityAnalysisDbContext(options))
                    {
                        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA agent", ct);
                        await db.Database.ExecuteSqlRawAsync("SELECT TOP (0) * INTO agent.YaraScans FROM security.YaraScans", ct);
                        var securityId = Guid.CreateVersion7(); var otherId = Guid.CreateVersion7();
                        var hash = new byte[32]; var now = DateTimeOffset.UtcNow;
                        foreach (var id in new[] { securityId, otherId })
                            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.WorkReceipts (MessageId, PayloadHash, CompletedAt) VALUES ({id}, {hash}, {now})", ct);
                        var work = new TemporalWorkRequest("security", new ServiceWork(HostLogDispatch.CombinedMessageType, "{}"));
                        var payload = JsonSerializer.Serialize(work);
                        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({securityId}, N'temporal.service-work', {payload}, {now}, {now}, 2, 0)", ct);
                        await SecurityDataMigration.CopyAsync(source.ConnectionString, dedicated.ConnectionString, true, ct);
                        await SecurityDataMigration.CopyAsync(source.ConnectionString, shared.ConnectionString, false, ct);
                        await using var dedicatedDb = new SecurityAnalysisDbContext(SecurityOptions(dedicated.ConnectionString));
                        await using var sharedDb = new SecurityAnalysisDbContext(SecurityOptions(shared.ConnectionString));
                        Assert.AreEqual(2, await dedicatedDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct));
                        Assert.AreEqual(1, await sharedDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct));
                        var migrated = await sharedDb.Database.SqlQueryRaw<Guid>("SELECT MessageId AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct);
                        Assert.AreEqual(securityId, migrated);
                    }
                }, inner), token), context.CancellationToken);

    private static DbContextOptions<SecurityAnalysisDbContext> SecurityOptions(string connection) =>
        new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
    private static async Task InitializeAsync(string connection, CancellationToken token)
    {
        await using (var db = new SecurityAnalysisDbContext(SecurityOptions(connection))) await db.Database.MigrateAsync(token);
        var scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using var scheduler = new SchedulingDbContext(scheduling);
        await scheduler.Database.MigrateAsync(token);
    }
}
