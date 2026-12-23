using System.Text.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Groups;
using Vigiloom.Resources.Application;
using Vigiloom.Contracts.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.ApplicationLogs;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Work;
using Vigiloom.Resources.DeploymentLinks;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApplicationDeletionTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PermanentDeletionRemovesOnlyTheChosenApplicationAndRetainsAudit(bool withInstance) =>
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
            await using OperationsDbContext operations = new(Options<OperationsDbContext>("operations"));
            DbContextOptions<CentralLogsDbContext> logsOptions = Options<CentralLogsDbContext>("logs", "__EFMigrationsHistory_CentralLogs");
            await using CentralLogsDbContext logs = new(logsOptions);
            await db.Database.MigrateAsync(token);
            await resources.Database.MigrateAsync(token);
            await links.Database.MigrateAsync(token);
            await scheduling.Database.MigrateAsync(token);
            await operations.Database.MigrateAsync(token);
            await logs.Database.MigrateAsync(token);
            const string previous = "20261222142106_CompressTimelineIndexes";
            if (withInstance)
            {
                await operations.Database.MigrateAsync(previous, token);
                await operations.Database.MigrateAsync(token);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid actor = Guid.CreateVersion7();
            ApplicationService app = new(false, "orders", "prod", "Orders", "", now);
            ApplicationService retained = new(false, "billing", "prod", "Billing", "", now);
            Group group = new("QA", now);
            resources.Groups.Add(group);
            resources.ApplicationServices.AddRange(app, retained);
            await resources.SaveChangesAsync(token);
            resources.ServiceGroups.AddRange(new ServiceGroup(group.Id, app.Id), new ServiceGroup(group.Id, retained.Id));
            await resources.SaveChangesAsync(token);
            MonitoredService service = MonitoredService.FromResource(app.Id, false, "orders", "prod", "Orders", now, "");
            db.Services.AddRange(service, MonitoredService.FromResource(retained.Id, false, "billing", "prod", "Billing", now, ""));
            await db.SaveChangesAsync(token);
            Guid? instanceId = null;
            if (withInstance)
            {
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                    app.Id, "orders", "prod", "orders-1", token);
                await transaction.CommitAsync(token);
                instanceId = await db.Instances.Select(x => x.Id).SingleAsync(token);
                Device device = new("Router", "router.example", false, now);
                resources.Devices.Add(device);
                await resources.SaveChangesAsync(token);
                links.Links.Add(new DeploymentLink(device.Id, instanceId.Value, actor, "current", now));
                await links.SaveChangesAsync(token);
            }
            HealthTarget target = new(app.Id, instanceId, "http://orders/health", 30, 5, 3, 2, now);
            db.HealthTargets.Add(target);
            db.HealthObservations.Add(new(target.Id, 1, 1, new byte[8], null, new byte[8], new byte[8], HealthObservationKind.Healthy, now, now));
            await db.SaveChangesAsync(token);
            TimelineWriter timeline = new();
            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), timeline);
            ApplicationLogSubmission Report(Guid id) => new(id, id, id == app.Id ? instanceId : null, [], [], "", "", [new(now, false, false, null, null, [1])]);
            await ingestion.ReceiveAsync(Report(app.Id), token);
            await ingestion.ReceiveAsync(Report(retained.Id), token);
            Assert.AreEqual(2, await logs.LogRecords.CountAsync(token));
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler receiver = new(config, new NotificationWriter(), new OperationAuditWriter(), timeline);
            ServiceWork Health() => new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(
                new(target.Id, app.Id, instanceId, 1, ServiceHealthState.Unhealthy, now, "Orders", "prod"), 0, [])), Guid.CreateVersion7().ToString("D"));
            await receiver.ExecuteAsync(Health(), token);
            EventOutbox events = new(new OutboxWriter([new Fixtures.NoopEventOutboxHandler()]));
            PooledDbContextFactory<ResourcesDbContext> factory = new(Options<ResourcesDbContext>("resources"));
            ApplicationLifecycle lifecycle = new(factory, new ResourceWork(events));
            ApplicationCatalog catalog = new(factory);
            ServiceGroupManagement memberships = new(factory, new GroupManagement(factory, TimeProvider.System),
                TimeProvider.System, new GroupAuditOutbox(new ResourceWork(events)));
            string original = Convert.ToBase64String(app.Version);
            if (!withInstance)
            {
                foreach (string action in new[] { "stop", "resume", "archive", "restore" })
                {
                    ManagedServiceSummary before = (await catalog.GetAsync(app.Id, token))!;
                    Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(app.Id, new(before.Version, action, actor), token));
                    ManagedServiceSummary after = (await catalog.GetAsync(app.Id, token))!;
                    Assert.AreEqual(action == "archive", after.ArchivedAt.HasValue);
                    Assert.AreEqual(action != "resume", after.StoppedAt.HasValue);
                    if (action is "archive" or "restore")
                    {
                        GroupServicePage archived = await memberships.ListAsync(group.Id, false, true, null, 1, token, archived: true);
                        GroupServicePage active = await memberships.ListAsync(group.Id, false, true, null, 1, token);
                        Assert.AreEqual(action == "archive", archived.Items.Any(item => item.Id == app.Id));
                        Assert.AreEqual(action == "restore", active.Items.Any(item => item.Id == app.Id));
                        Assert.Contains(retained.Id, active.Items.Select(item => item.Id));
                    }
                }
                Assert.AreEqual(ApplicationStateChangeStatus.Conflict, await lifecycle.ChangeAsync(app.Id, new(original, "delete", actor), token));
            }
            string version = (await catalog.GetAsync(app.Id, token))!.Version;
            Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(app.Id, new(version, "delete", actor), token));
            Assert.IsNull(await catalog.GetAsync(app.Id, token));
            GroupResult stale = await memberships.ChangeAsync(group.Id,
                new(Convert.ToBase64String(group.Version), [app.Id], []), actor, token);
            Assert.AreEqual(GroupResultStatus.Invalid, stale.Status);
            Assert.AreEqual(retained.Id, await resources.ServiceGroups.Select(x => x.ServiceId).SingleAsync(token));
            async Task<ServiceEvent[]> ReadEventsAsync() => (await scheduling.Database.SqlQueryRaw<string>(
                "SELECT Payload AS [Value] FROM scheduling.Outbox").ToArrayAsync(token)).Select(x => JsonSerializer.Deserialize<ServiceEvent>(x)!).ToArray();
            ServiceEvent request = (await ReadEventsAsync()).Single(x => x.Kind == nameof(ApplicationDeleted));
            Guid deletedId = JsonSerializer.Deserialize<ApplicationDeleted>(request.Payload)!.ServiceId;
            PooledDbContextFactory<ServiceObservabilityDbContext> observationFactory = new(observations);
            await ApplicationDeletion.ApplyAsync(observationFactory, events, deletedId, token);
            await ApplicationDeletion.ApplyAsync(observationFactory, events, deletedId, token);
            ServiceEvent[] messages = await ReadEventsAsync();
            ServiceEvent cleanup = messages.Single(x => x.Kind == nameof(ApplicationHistoryDeleted));
            await new InstanceDeploymentCleanup(new PooledDbContextFactory<ResourceDeploymentLinksDbContext>(deployments)).HandleAsync(cleanup, token);
            foreach (ServiceEvent message in messages.Where(x => x.Kind is nameof(ApplicationHistoryDeleted) or nameof(ApplicationStateAudit)))
                await receiver.ExecuteAsync(new(message.Kind, message.Payload, message.Id.ToString("D")), token);
            await receiver.ExecuteAsync(Health(), token);
            await ingestion.ReceiveBatchAsync([Report(app.Id)], token);
            Assert.IsFalse(await links.Links.AnyAsync(token));
            Assert.IsFalse(await db.HealthObservations.AnyAsync(token));
            Assert.IsFalse(await db.Instances.AnyAsync(token));
            Assert.AreEqual(retained.Id, await db.Services.Select(x => x.Id).SingleAsync(token));
            Assert.AreEqual(retained.Id, await logs.LogRecords.Select(x => x.ServiceId).SingleAsync(token));
            Assert.IsFalse(await operations.Set<TimelineRecord>().AnyAsync(x => x.ResourceId == app.Id, token));
            Assert.IsFalse(await operations.Set<ServiceHealthAlert>().AnyAsync(token));
            Assert.IsFalse(await operations.Set<Notification>().AnyAsync(token));
            Assert.IsTrue(await operations.Database.SqlQuery<Guid>($"SELECT ResourceId AS [Value] FROM operations.AuditEvents WHERE ResourceId={app.Id}").AnyAsync(token));
            if (withInstance)
            {
                Microsoft.Data.SqlClient.SqlException error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
                    () => operations.Database.MigrateAsync(previous, token));
                Assert.AreEqual(51000, error.Number);
            }
        }, context.CancellationToken);
}
