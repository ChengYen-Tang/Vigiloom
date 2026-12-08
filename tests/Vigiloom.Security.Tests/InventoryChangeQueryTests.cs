using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InventoryChangeQueryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Query_PagesSameTimestampWithoutDuplicatesAndScopesDevice() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 0);
            InventoryChunk chunk = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 0, 2, new byte[32], []);
            InventorySnapshot snapshot = new(owner, chunk, now);
            for (int i = 0; i < 101; i++)
            {
                InventoryEntry item = new($"p{i}", $"package-{i}", "1", "x64");
                db.InventoryChanges.Add(new InventoryChangeRecord(snapshot, now, (int)InventoryChangeType.Added, item.Key, null, JsonSerializer.Serialize(item)));
            }
            await db.SaveChangesAsync(token);
            InventoryChangeQuery query = new(new Factory(options));
            HashSet<string> seen = new(StringComparer.Ordinal);
            string? cursor = null;
            List<int> pageCounts = new();
            do
            {
                InventoryChangePage page = await query.GetAsync(owner.DeviceId, now.AddHours(-1), now.AddHours(1), InventorySource.LinuxDpkg, cursor, token);
                pageCounts.Add(page.Items.Count);
                foreach (InventoryChangeView? change in page.Items) Assert.IsTrue(seen.Add(change.After!.Key));
                cursor = page.NextCursor;
            } while (cursor is not null);
            CollectionAssert.AreEqual(new[] { 50, 50, 1 }, pageCounts);
            Assert.HasCount(101, seen);
            Assert.IsEmpty((await query.GetAsync(Guid.CreateVersion7(), now.AddHours(-1), now.AddHours(1), null, null, token)).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => query.GetAsync(owner.DeviceId, now.AddHours(-1), now.AddHours(1), null, "invalid", token));
        }, TestContext.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
}
