using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApplicationDiscoveryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task NamespacesRemainDistinctWhenServiceIsApproved() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (ResourcesDbContext db = new(options)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<ResourcesDbContext> factory = new(options);
            ApplicationDiscovery discovery = new(factory);
            ApplicationObservation observation = new(Guid.CreateVersion7(), "api", "prod", "API", "A");
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation, token));
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation with { ServiceNamespace = "B" }, token));
            await using (ResourcesDbContext db = new(options))
            {
                db.ApplicationServices.Add(new ApplicationService(observation.SourceId, observation.ServiceKey, observation.Environment,
                    observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(ApplicationObservationStatus.AlreadyApproved, await discovery.ObserveAsync(observation, token));
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation with { ServiceNamespace = "B" }, token));
            await using (ResourcesDbContext db = new(options)) Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task UnregisteredTelemetryDoesNotCreateCandidates() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (ResourcesDbContext db = new(options)) await db.Database.MigrateAsync(token);
            ApplicationDiscovery discovery = new(new PooledDbContextFactory<ResourcesDbContext>(options));
            ApplicationObservation observation = new(Guid.CreateVersion7(), "orders", "production", "Orders", "company");
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation, token));
            await using (ResourcesDbContext db = new(options)) Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(token));
            await using (ResourcesDbContext db = new(options))
            {
                db.ApplicationServices.Add(new ApplicationService(observation.SourceId, observation.ServiceKey, observation.Environment,
                    observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(ApplicationObservationStatus.AlreadyApproved, await discovery.ObserveAsync(observation, token));
        }, TestContext.CancellationToken);

}
