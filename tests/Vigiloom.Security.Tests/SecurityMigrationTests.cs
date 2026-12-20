using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Domain;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityMigrationTests(TestContext context)
{
    [TestMethod]
    [DoNotParallelize]
    public Task CopiesAllSecurityTablesWithAgentAndSourceIdentity() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(source.ConnectionString, token);
            await SecurityTestDatabase.InitializeAsync(source.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(source.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 2);
            Guid scanId = Guid.CreateVersion7();
            Guid sourceId;
            Guid revisionId;
            await using (SecurityAnalysisDbContext db = new(options))
            {
                IntelligenceSource feed = new() { Key = "migration-test", Enabled = true };
                sourceId = feed.Id;
                db.IntelligenceSources.Add(feed);
                IntelligenceRevision revision = new()
                { SourceId = sourceId, UpstreamVersion = "1", RetrievedAt = DateTimeOffset.UtcNow,
                    Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test" };
                revisionId = revision.Id;
                db.IntelligenceRevisions.Add(revision);
                db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = sourceId, RevisionId = revisionId, ActivatedAt = DateTimeOffset.UtcNow });
                db.InventorySources.Add(new InventorySourceState(owner, InventorySource.HostSystem));
                await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA agent", token);
                await db.Database.ExecuteSqlRawAsync("SELECT TOP (0) * INTO agent.YaraScans FROM security.YaraScans", token);
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE agent.YaraScans DROP COLUMN StartedAt, RuleName, Directory, ChangedKeysJson", token);
                string filePath = "/tmp/test";
                string rules = "rule test { condition: true }";
                string output = "match";
                await db.Database.ExecuteSqlAsync($"INSERT INTO agent.YaraScans (Id, AgentId, DeviceId, RequestedBy, FilePath, Rules, MaximumBytes, TimeoutSeconds, RequestedAt, Outcome, Output, CompletedAt) VALUES ({scanId}, {owner.AgentId}, {owner.DeviceId}, {Guid.CreateVersion7()}, {filePath}, {rules}, {1024L}, {30}, {DateTimeOffset.UtcNow}, {1}, {output}, {DateTimeOffset.UtcNow})", token);
            }
            await SecurityTestDatabase.InitializeAsync(target.ConnectionString, token);
            await SecurityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, false, token);
            DbContextOptions<SecurityAnalysisDbContext> targetOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using (SecurityAnalysisDbContext db = new(targetOptions))
            {
                Assert.IsTrue(await db.IntelligenceSources.AnyAsync(x => x.Id == sourceId && x.Key == "migration-test", token));
                Assert.IsTrue(await db.IntelligenceActivations.AnyAsync(x => x.SourceId == sourceId && x.RevisionId == revisionId, token));
                Assert.IsTrue(await db.InventorySources.AnyAsync(x => x.AgentId == owner.AgentId && x.DeviceId == owner.DeviceId && x.DeviceGeneration == 2, token));
                YaraScan migrated = await db.YaraScans.SingleAsync(x => x.Id == scanId, token);
                Assert.AreEqual(owner.AgentId, migrated.AgentId);
                Assert.AreEqual(owner.DeviceId, migrated.DeviceId);
                Assert.AreEqual("match", migrated.Output);
                Assert.IsNull(migrated.StartedAt);
                Assert.IsFalse(migrated.Directory);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => SecurityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, false, token));
        }, outer), context.CancellationToken);
}
