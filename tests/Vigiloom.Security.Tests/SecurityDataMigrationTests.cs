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
                    DbContextOptions<SecurityAnalysisDbContext> options = SecurityOptions(source.ConnectionString);
                    await using (SecurityAnalysisDbContext db = new(options))
                    {
                        await db.Database.MigrateAsync("20261220082730_YaraRuleLibrary", ct);
                        byte[] document = new byte[2048];
                        byte[] digest = System.Security.Cryptography.SHA256.HashData(document);
                        await db.Database.ExecuteSqlAsync($"INSERT INTO security.MsrcArtifacts (Digest, Content, IndexedCveCount, IndexedProductCount, ProductIndexComplete) VALUES ({digest}, {document}, -1, -1, 0)", ct);
                        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA agent", ct);
                        await db.Database.ExecuteSqlRawAsync("SELECT TOP (0) * INTO agent.YaraScans FROM security.YaraScans", ct);
                        Guid securityId = Guid.CreateVersion7(); Guid otherId = Guid.CreateVersion7();
                        byte[] hash = new byte[32]; DateTimeOffset now = DateTimeOffset.UtcNow;
                        foreach (Guid id in new[] { securityId, otherId })
                            await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.WorkReceipts (MessageId, PayloadHash, CompletedAt) VALUES ({id}, {hash}, {now})", ct);
                        TemporalWorkRequest work = new("security", new ServiceWork(HostLogDispatch.CombinedMessageType, "{}"));
                        string payload = JsonSerializer.Serialize(work);
                        await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({securityId}, N'temporal.service-work', {payload}, {now}, {now}, 2, 0)", ct);
                        await SecurityDataMigration.CopyAsync(source.ConnectionString, dedicated.ConnectionString, true, ct);
                        await using SecurityAnalysisDbContext copy = new(SecurityOptions(dedicated.ConnectionString));
                        Assert.IsNull(await copy.MsrcArtifacts.Select(x => x.OriginalLength).SingleAsync(ct));
                        Assert.AreSequenceEqual(document, await copy.MsrcArtifacts.Select(x => x.Content).SingleAsync(ct));
                        await SecurityDataMigration.CopyAsync(source.ConnectionString, shared.ConnectionString, false, ct);
                        await using SecurityAnalysisDbContext dedicatedDb = new(SecurityOptions(dedicated.ConnectionString));
                        await using SecurityAnalysisDbContext sharedDb = new(SecurityOptions(shared.ConnectionString));
                        Assert.AreEqual(2, await dedicatedDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct));
                        Assert.AreEqual(1, await sharedDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct));
                        Guid migrated = await sharedDb.Database.SqlQueryRaw<Guid>("SELECT MessageId AS [Value] FROM scheduling.WorkReceipts").SingleAsync(ct);
                        Assert.AreEqual(securityId, migrated);
                    }
                }, inner), token), context.CancellationToken);

    private static DbContextOptions<SecurityAnalysisDbContext> SecurityOptions(string connection) =>
        new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
    private static async Task InitializeAsync(string connection, CancellationToken token)
    {
        await using (SecurityAnalysisDbContext db = new(SecurityOptions(connection))) await db.Database.MigrateAsync(token);
        DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using SchedulingDbContext scheduler = new(scheduling);
        await scheduler.Database.MigrateAsync(token);
    }
}
