using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DeploymentLinkMigrationTests(TestContext context)
{
    [TestMethod]
    public Task MigrationDoesNotDiscardRecordedRelationships() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ResourcesDbContext> resources = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            DbContextOptions<ResourceDeploymentLinksDbContext> linksOptions = new DbContextOptionsBuilder<ResourceDeploymentLinksDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(ResourceDeploymentLinksDbContext.MigrationHistory, "resources")).Options;
            await using (ResourcesDbContext db = new(resources)) await db.Database.MigrateAsync(token);
            Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
            await using (ResourcesDbContext db = new(resources)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
            await using ResourceDeploymentLinksDbContext links = new(linksOptions);
            await links.Database.MigrateAsync(token);
            links.Links.Add(new DeploymentLink(device.Id, Guid.CreateVersion7(), Guid.CreateVersion7(), "verified", DateTimeOffset.UtcNow));
            await links.SaveChangesAsync(token);
            SqlException failure = await Assert.ThrowsAsync<SqlException>(() => links.GetService<IMigrator>().MigrateAsync("0", token));
            Assert.AreEqual(51000, failure.Number);
            Assert.AreEqual(1, await links.Links.CountAsync(token));
        }, context.CancellationToken);
}
