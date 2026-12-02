using System.Text.Json;
using Vigiloom.Contracts.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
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
            await using OperationsDbContext operations = new(Options<OperationsDbContext>("operations"));
            DbContextOptions<CentralLogsDbContext> logsOptions = Options<CentralLogsDbContext>("logs", "__EFMigrationsHistory_CentralLogs");
            await using CentralLogsDbContext logs = new(logsOptions);
            await using LogAdmissionDbContext quota = new(Options<LogAdmissionDbContext>("logquota"));
            await db.Database.MigrateAsync(token);
            await resources.Database.MigrateAsync(token);
            await links.Database.MigrateAsync(token);
            await scheduling.Database.MigrateAsync(token);
            await operations.Database.MigrateAsync(token);
            await logs.Database.MigrateAsync(token);
            await quota.Database.MigrateAsync(token);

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
            HealthTarget target = new(service.Id, instance.Id, "http://old/health", 30, 5, 3, 2, now);
            db.HealthTargets.Add(target);
            await db.SaveChangesAsync(token);
            string version = Convert.ToBase64String(instance.Version);
            Device device = new("Router", "router.example", false, now);
            resources.Devices.Add(device);
            await resources.SaveChangesAsync(token);
            DeploymentLink ended = new(device.Id, instance.Id, actor, "previous", now);
            ended.End(now);
            DeploymentLink other = new(device.Id, Guid.CreateVersion7(), actor, "keep", now);
            links.Links.AddRange(ended, other, new DeploymentLink(device.Id, instance.Id, actor, "current", now));
            await links.SaveChangesAsync(token);
            TimelineWriter timeline = new();
            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), timeline);
            ApplicationLogSubmission Report(Guid id) => new(source.Id, service.Id, id, [], [], "", "",
                [new(now, false, false, null, null, [1])]);
            ApplicationLogSubmission[] mixed = [Report(instance.Id), Report(other.ServiceInstanceId)];
            Assert.AreEqual(LogReceiptStatus.Accepted, (await ingestion.ReceiveBatchAsync(mixed, token)).Status);
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler receiver = new(config, new NotificationWriter(), new OperationAuditWriter(), timeline);
            Task RecordTraceAsync(Guid? contributor, byte number)
            {
                byte[] trace = new byte[16];
                trace[15] = number;
                EventTimelineDelivery delivery = new(Guid.CreateVersion7(), new("service-trace", now, service.Id, "service",
                    "Trace failed", $"Trace {number}", $"/services/{service.Id:D}")) { TraceId = trace, InstanceId = contributor };
                return receiver.ExecuteAsync(new(EventTimelineWork.Kind, JsonSerializer.Serialize(delivery), delivery.MessageId.ToString("D")), token);
            }
            await RecordTraceAsync(instance.Id, 1);
            await RecordTraceAsync(instance.Id, 2);
            await RecordTraceAsync(other.ServiceInstanceId, 2);
            await RecordTraceAsync(null, 3);
            await RecordTraceAsync(instance.Id, 3);
            await RecordTraceAsync(instance.Id, 4);
            await RecordTraceAsync(null, 4);
            ServiceWork Health(Guid id, Guid targetId, long generation) => new(HealthTransitionDelivery.Kind,
                JsonSerializer.Serialize(new HealthTransitionDelivery(new(targetId, service.Id, id, generation,
                    ServiceHealthState.Unhealthy, now, "Orders", "prod"), generation - 1, [])), Guid.CreateVersion7().ToString("D"));
            Guid otherTarget = Guid.CreateVersion7();
            await receiver.ExecuteAsync(Health(instance.Id, target.Id, 1), token);
            await receiver.ExecuteAsync(Health(instance.Id, Guid.CreateVersion7(), 1), token);
            await receiver.ExecuteAsync(Health(other.ServiceInstanceId, otherTarget, 1), token);
            Notification[] notices = await operations.Set<Notification>().AsNoTracking().OrderBy(n => n.RowId).ToArrayAsync(token);
            LineDelivery Delivery(int first, int count) => new()
            {
                NotificationId = notices[first].Id, GroupId = Guid.CreateVersion7(), Recipient = "isolated",
                Text = string.Join("\n\n", notices.Skip(first).Take(count).Select(n => $"{n.Title}\n{n.Detail}")), CreatedAt = now
            };
            LineDelivery sharedDelivery = Delivery(0, 3);
            operations.Set<LineDelivery>().AddRange(Delivery(0, 1), Delivery(0, 2), sharedDelivery);
            await operations.SaveChangesAsync(token);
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
            // Previously queued messages identify the instance without enumerating its health targets.
            string previousPayload = JsonSerializer.Serialize(new { ServiceId = service.Id, InstanceId = instance.Id });
            await receiver.ExecuteAsync(new(nameof(ServiceInstanceDeleted), previousPayload, Guid.CreateVersion7().ToString("D")), token);
            Assert.AreEqual(otherTarget, await operations.Set<HealthTransitionCursor>().Select(x => x.TargetId).SingleAsync(token));
            Assert.AreEqual(target.Id, JsonSerializer.Deserialize<ServiceInstanceDeleted>(deletion.Payload)!.HealthTargetIds.Single());
            foreach (ServiceEvent message in events)
                await receiver.ExecuteAsync(new(message.Kind, message.Payload, message.Id.ToString("D")), token);
            await receiver.ExecuteAsync(Health(instance.Id, target.Id, 2), token);
            Assert.AreEqual(LogReceiptStatus.Accepted, (await ingestion.ReceiveBatchAsync(mixed, token)).Status);
            Assert.AreEqual(2, await logs.LogRecords.CountAsync(token));
            Assert.AreEqual(2, await logs.LogContexts.CountAsync(token));
            Assert.IsFalse(await logs.LogRecords.AnyAsync(x => x.InstanceId != other.ServiceInstanceId, token));
            Assert.AreEqual(otherTarget, await operations.Set<HealthTransitionCursor>().Select(x => x.TargetId).SingleAsync(token));
            Assert.AreEqual(otherTarget, await operations.Set<ServiceHealthAlert>().Select(x => x.TargetId).SingleAsync(token));
            Assert.AreEqual(otherTarget, await operations.Set<Notification>().Select(x => x.EvidenceId).SingleAsync(token));
            Assert.AreEqual(sharedDelivery.Id, await operations.Set<LineDelivery>().Select(x => x.Id).SingleAsync(token));
            await RecordTraceAsync(instance.Id, 1);
            byte[][] retainedTraces = await operations.Set<TimelineRecord>().Where(x => x.Source == "service-trace")
                .OrderBy(x => x.TraceId).Select(x => x.TraceId!).ToArrayAsync(token);
            CollectionAssert.AreEqual(new byte[] { 2, 3, 4 }, retainedTraces.Select(trace => trace[15]).ToArray());
            Assert.AreEqual(3, await operations.Set<TimelineRecord>().CountAsync(x => x.Source != "service-trace", token));
            Assert.AreEqual(instance.Id, await operations.Database.SqlQueryRaw<Guid>(
                "SELECT ResourceId AS [Value] FROM operations.AuditEvents").SingleAsync(token));
        }, context.CancellationToken);
}
