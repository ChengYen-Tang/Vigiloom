using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Resources.DeploymentLinks;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InstanceDeletionDeliveryTests(TestContext context)
{
    [TestMethod]
    public Task DeletionCommitsAuditAndCleanupTogetherAndRedeliveryPreservesOtherLinks() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<T> Options<T>(string schema, string history = "__EFMigrationsHistory") where T : DbContext =>
                new DbContextOptionsBuilder<T>().UseSqlServer(database.ConnectionString,
                    sql => sql.MigrationsHistoryTable(history, schema)).Options;

            DbContextOptions<ServiceObservabilityDbContext> observations = Options<ServiceObservabilityDbContext>("service");
            DbContextOptions<ResourceDeploymentLinksDbContext> deployments = Options<ResourceDeploymentLinksDbContext>(
                "resources", ResourceDeploymentLinksDbContext.MigrationHistory);
            await using ServiceObservabilityDbContext db = new(observations);
            await using ResourcesDbContext resources = new(Options<ResourcesDbContext>("resources"));
            await using ResourceDeploymentLinksDbContext links = new(deployments);
            await using SchedulingDbContext scheduling = new(Options<SchedulingDbContext>("scheduling"));
            await db.Database.MigrateAsync(token);
            await resources.Database.MigrateAsync(token);
            await links.Database.MigrateAsync(token);
            await scheduling.Database.MigrateAsync(token);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid actor = Guid.CreateVersion7();
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            db.Sources.Add(source);
            db.Services.Add(service);
            await db.SaveChangesAsync(token);
            await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                    source.Id, "orders", "prod", "old", token);
                await transaction.CommitAsync(token);
            }
            ServiceInstance instance = await db.Instances.AsNoTracking().SingleAsync(token);
            string version = Convert.ToBase64String(instance.Version);
            Device device = new("Router", "router.example", false, now);
            resources.Devices.Add(device);
            await resources.SaveChangesAsync(token);
            DeploymentLink ended = new(device.Id, instance.Id, actor, "previous", now);
            ended.End(now);
            DeploymentLink other = new(device.Id, Guid.CreateVersion7(), actor, "keep", now);
            links.Links.AddRange(ended, other, new DeploymentLink(device.Id, instance.Id, actor, "current", now));
            await links.SaveChangesAsync(token);
            OutboxWriter writer = new([new Fixtures.NoopTemporalOutboxHandler()]);
            ServiceInstanceAdministration admin = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(observations),
                new EventAuditWriter(writer));
            EventOutbox failing = new(new OutboxWriter([]));
            await Assert.ThrowsAsync<ArgumentException>(() => admin.DeleteAsync(service.Id, instance.Id, version, actor, failing, token));
            Assert.IsTrue(await db.Instances.AnyAsync(x => x.Id == instance.Id, token));
            Assert.AreEqual(0, await scheduling.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));

            Assert.AreEqual(InstanceChangeStatus.Updated, await admin.DeleteAsync(service.Id, instance.Id, version, actor, new EventOutbox(writer), token));
            string[] envelopes = await scheduling.Database.SqlQueryRaw<string>("SELECT Payload AS [Value] FROM scheduling.Outbox").ToArrayAsync(token);
            ServiceEvent[] events = envelopes.Select(payload => JsonSerializer.Deserialize<ServiceEvent>(payload)!).ToArray();
            Assert.HasCount(2, events);
            Assert.IsTrue(events.Any(message => message.Kind == OperationAuditWork.Kind));
            ServiceEvent deletion = events.Single(message => message.Kind == nameof(ServiceInstanceDeleted));
            InstanceDeploymentCleanup cleanup = new(new PooledDbContextFactory<ResourceDeploymentLinksDbContext>(deployments));
            await cleanup.HandleAsync(deletion, token);
            await cleanup.HandleAsync(deletion, token);
            Assert.AreEqual(other.Id, await links.Links.Select(x => x.Id).SingleAsync(token));
            Assert.IsTrue(await resources.Devices.AnyAsync(x => x.Id == device.Id, token));
        }, context.CancellationToken);
}
