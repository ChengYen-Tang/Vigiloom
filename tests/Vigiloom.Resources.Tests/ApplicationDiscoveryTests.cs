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
            var options = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (var db = new ResourcesDbContext(options)) await db.Database.MigrateAsync(token);
            var factory = new PooledDbContextFactory<ResourcesDbContext>(options);
            var discovery = new ApplicationDiscovery(factory);
            var observation = new ApplicationObservation(Guid.CreateVersion7(), "api", "prod", "API", "A");
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation, token));
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation with { ServiceNamespace = "B" }, token));
            await using (var db = new ResourcesDbContext(options))
            {
                db.ApplicationServices.Add(new ApplicationService(observation.SourceId, observation.ServiceKey, observation.Environment,
                    observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(ApplicationObservationStatus.AlreadyApproved, await discovery.ObserveAsync(observation, token));
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation with { ServiceNamespace = "B" }, token));
            await using (var db = new ResourcesDbContext(options)) Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task UnregisteredTelemetryDoesNotCreateCandidates() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (var db = new ResourcesDbContext(options)) await db.Database.MigrateAsync(token);
            var discovery = new ApplicationDiscovery(new PooledDbContextFactory<ResourcesDbContext>(options));
            var observation = new ApplicationObservation(Guid.CreateVersion7(), "orders", "production", "Orders", "company");
            Assert.AreEqual(ApplicationObservationStatus.Recorded, await discovery.ObserveAsync(observation, token));
            await using (var db = new ResourcesDbContext(options)) Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(token));
            await using (var db = new ResourcesDbContext(options))
            {
                db.ApplicationServices.Add(new ApplicationService(observation.SourceId, observation.ServiceKey, observation.Environment,
                    observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(ApplicationObservationStatus.AlreadyApproved, await discovery.ObserveAsync(observation, token));
        }, TestContext.CancellationToken);

}
