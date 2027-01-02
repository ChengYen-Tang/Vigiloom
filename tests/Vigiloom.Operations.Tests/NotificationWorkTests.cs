using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NotificationWorkTests(TestContext context)
{
    [TestMethod]
    public Task HealthTransitionsRetryInOrderAndPreserveAlertHistory() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
            Guid target = Guid.CreateVersion7(); Guid service = Guid.CreateVersion7(); DateTimeOffset now = DateTimeOffset.UtcNow;
            HealthTransition down = new(target, service, null, 5, ServiceHealthState.Unhealthy, now, "Orders", "production");
            HealthTransition unknown = down with { Generation = 6, ObservedAt = now.AddSeconds(5), State = ServiceHealthState.Unknown };
            HealthTransition up = down with { Generation = 7, ObservedAt = now.AddSeconds(10), State = ServiceHealthState.Healthy };
            ResourceGroupSnapshot[] groups = [new ResourceGroupSnapshot(Guid.CreateVersion7(), "Backend")];
            ServiceWork downWork = new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(down, 0, groups)), Guid.CreateVersion7().ToString("D"));
            ServiceWork unknownWork = new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(unknown, 5, groups)), Guid.CreateVersion7().ToString("D"));
            ServiceWork upWork = new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(up, 6, groups)), Guid.CreateVersion7().ToString("D"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(upWork, token));
            await handler.ExecuteAsync(downWork, token);
            await handler.ExecuteAsync(unknownWork, token);
            await using (OperationsDbContext pending = await factory.CreateDbContextAsync(token))
            {
                Assert.IsNull((await pending.Set<ServiceHealthAlert>().SingleAsync(token)).RecoveredAt);
                Assert.AreEqual(1, await pending.Set<Notification>().CountAsync(token));
            }
            await handler.ExecuteAsync(upWork, token);
            await handler.ExecuteAsync(downWork, token);
            await using OperationsDbContext result = await factory.CreateDbContextAsync(token);
            Assert.IsNotNull((await result.Set<ServiceHealthAlert>().SingleAsync(token)).RecoveredAt);
            Assert.AreEqual(2, await result.Set<Notification>().CountAsync(token));
            Assert.IsTrue((await result.Set<Notification>().ToListAsync(token)).All(x => x.Detail.Contains("Backend")));
            Assert.AreEqual(7L, (await result.Set<HealthTransitionCursor>().SingleAsync(token)).Generation);

            Guid instance = Guid.CreateVersion7();
            HealthTransition again = down with { Generation = 8, InstanceId = instance, ObservedAt = now.AddSeconds(15) };
            HealthTransition retired = again with { Generation = 9, ObservedAt = now.AddSeconds(20), State = ServiceHealthState.Unknown, InstanceRetired = true };
            await handler.ExecuteAsync(new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(again, 7, groups)), Guid.CreateVersion7().ToString("D")), token);
            await handler.ExecuteAsync(new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(new HealthTransitionDelivery(retired, 8, groups)), Guid.CreateVersion7().ToString("D")), token);
            await using OperationsDbContext retiredResult = await factory.CreateDbContextAsync(token);
            ServiceHealthAlert closed = await retiredResult.Set<ServiceHealthAlert>().SingleAsync(x => x.State == -1, token);
            Assert.IsNotNull(closed.RecoveredAt);
            Assert.AreEqual(3, await retiredResult.Set<Notification>().CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task PingTransitionsRetryInOrderAndPreserveAlertHistory() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
            Guid device = Guid.CreateVersion7(); DateTimeOffset now = DateTimeOffset.UtcNow;
            PingTransition down = new(device, "router.example", 5, now, Reachability.Reachable, Reachability.Unreachable, new("Router", []));
            PingTransition up = down with { Generation = 7, OccurredAt = now.AddSeconds(10), Previous = Reachability.Unreachable, Current = Reachability.Reachable };
            ServiceWork downWork = new(PingTransitionDelivery.Kind, JsonSerializer.Serialize(new PingTransitionDelivery(down, 0)), Guid.CreateVersion7().ToString("D"));
            ServiceWork upWork = new(PingTransitionDelivery.Kind, JsonSerializer.Serialize(new PingTransitionDelivery(up, 5)), Guid.CreateVersion7().ToString("D"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(upWork, token));
            await using (OperationsDbContext failure = await factory.CreateDbContextAsync(token))
            {
                await failure.Database.ExecuteSqlRawAsync("ALTER TABLE operations.Notifications ADD CONSTRAINT CK_TestRejectPing CHECK ([Source] <> N'ping');", token);
                await Assert.ThrowsAsync<DbUpdateException>(() => handler.ExecuteAsync(downWork, token));
                Assert.IsFalse(await failure.Set<PingTransitionCursor>().AnyAsync(token));
                Assert.IsFalse(await failure.Set<PingAlert>().AnyAsync(token));
                Assert.IsFalse(await failure.Set<PingAlertEvent>().AnyAsync(token));
                Assert.IsFalse(await failure.Set<Notification>().AnyAsync(token));
                Assert.AreEqual(0, await failure.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(token));
                await failure.Database.ExecuteSqlRawAsync("ALTER TABLE operations.Notifications DROP CONSTRAINT CK_TestRejectPing;", token);
            }
            await handler.ExecuteAsync(downWork, token);
            await handler.ExecuteAsync(upWork, token);
            await handler.ExecuteAsync(downWork, token);
            PingTransition unknown = up with { Generation = 9, Previous = Reachability.Reachable, Current = Reachability.Unknown };
            await handler.ExecuteAsync(new(PingTransitionDelivery.Kind, JsonSerializer.Serialize(new PingTransitionDelivery(unknown, 7)), Guid.CreateVersion7().ToString("D")), token);
            await using OperationsDbContext result = await factory.CreateDbContextAsync(token);
            Assert.IsNotNull((await result.Set<PingAlert>().SingleAsync(token)).RecoveredAt);
            Assert.AreEqual(2, await result.Set<PingAlertEvent>().CountAsync(token));
            NotificationReader history = new(factory);
            MonitoringChange[] changes = await history.GetPingChangesAsync(new([device], now, now.AddSeconds(11)), token);
            Assert.HasCount(2, changes);
            Assert.AreEqual(new MonitoringChange(device, up.OccurredAt, MonitoringChangeKind.PingRecovered, down.Target), changes[0]);
            Assert.AreEqual(new MonitoringChange(device, now, MonitoringChangeKind.PingOffline, down.Target), changes[1]);
            Assert.IsEmpty(await history.GetPingChangesAsync(new([Guid.CreateVersion7()], now, now.AddSeconds(11)), token));
            Assert.IsEmpty(await history.GetPingChangesAsync(new([device], now.AddSeconds(1), up.OccurredAt), token));
            Assert.AreEqual(2, await result.Set<Notification>().CountAsync(token));
            Assert.AreEqual(9L, (await result.Set<PingTransitionCursor>().SingleAsync(token)).Generation);
        }, context.CancellationToken);

    [TestMethod]
    public Task ResourceServiceAuditWorkIsRecordedAndQueryable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
            Guid actor = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            Guid agent = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            object[] events =
            [
                new GroupAuditRecorded(actor, Guid.CreateVersion7(), now, GroupAction.Created, 0, 0),
                new PublicTemplateAuditRecorded(actor, Guid.CreateVersion7(), now, PublicationTemplateAction.Created, 0),
                new PublicationSettingAudit(actor, device, now, PublicationResourceKind.Device, false, true, true, false, false),
                new ApplicationApprovalAudit(actor, Guid.CreateVersion7(), now),
                new ApplicationStateAudit(actor, Guid.CreateVersion7(), "stop", now),
                new AgentRegistrationAudit(device, agent, null, "AgentEnrolled", now),
                new AgentVersionAssignmentAudit(device, agent, actor, null, Guid.CreateVersion7(), now)
            ];
            foreach (object? entry in events)
            {
                ServiceWork delivery = new(entry.GetType().Name, JsonSerializer.Serialize(entry, entry.GetType()), Guid.CreateVersion7().ToString("D"));
                await handler.ExecuteAsync(delivery, token);
                await handler.ExecuteAsync(delivery, token);
            }
            OperationAuditQuery query = new(now.AddMinutes(-1), now.AddMinutes(1));
            OperationAuditQueryService reader = new(factory);
            Assert.HasCount(1, (await reader.QueryGroupsAsync(query, token)).Items);
            Assert.HasCount(2, (await reader.QueryPublicationsAsync(query, token)).Items);
            Assert.HasCount(1, (await reader.QueryServiceApprovalsAsync(query, token)).Items);
            Assert.HasCount(1, (await reader.QueryServiceCollectionsAsync(query, token)).Items);
            IReadOnlyList<OperationAuditEntry> registrations = (await reader.QueryAgentRegistrationAsync(query, token)).Items;
            Assert.HasCount(2, registrations);
            OperationAuditEntry? enrolled = registrations.Single(item => item.AgentRegistration is not null);
            Assert.AreEqual(agent, enrolled.ActorId);
            Assert.IsTrue(enrolled.AgentRegistration!.AgentActor);
            OperationAuditEntry? assignment = registrations.Single(item => item.AgentAssignment is not null);
            Assert.AreEqual(actor, assignment.ActorId);
            Assert.AreEqual(agent, assignment.AgentAssignment!.AgentId);
        }, context.CancellationToken);

    [TestMethod]
    public Task RetryDoesNotDuplicateNotificationAndChangedDeliveryIsRejected() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
            NotificationRequest notification = new(Guid.CreateVersion7(), "ping", DateTimeOffset.UtcNow, "Ping unreachable", "Device: Router");
            ServiceWork work = new(NotificationWork.Kind, JsonSerializer.Serialize(notification), Guid.CreateVersion7().ToString("D"));
            await handler.ExecuteAsync(work, token);
            await handler.ExecuteAsync(work, token);
            await handler.ExecuteAsync(work with { DeliveryId = Guid.CreateVersion7().ToString("D") }, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(work with { Payload = JsonSerializer.Serialize(notification with { Detail = "changed" }) }, token));
            await using OperationsDbContext result = await factory.CreateDbContextAsync(token);
            Notification stored = await result.Set<Notification>().SingleAsync(token);
            Assert.AreEqual(notification.MessageId, stored.MessageId);
            Assert.AreEqual(notification.Detail, stored.Detail);

            OperationAudit audit = new(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                new GroupChanged(GroupAction.Created, 0, 0));
            EventAuditWriter writer = new(new OutboxWriter([new EventType()]));
            await using (OperationsDbContext source = await factory.CreateDbContextAsync(token))
            {
                await using IDbContextTransaction transaction = await source.Database.BeginTransactionAsync(token);
                Assert.Throws<ArgumentException>(() =>
                {
                    _ = writer.AppendAsync(source.Database.GetDbConnection(), transaction.GetDbTransaction(),
                        audit with { Details = new GroupChanged((GroupAction)999, 0, 0) }, token);
                });
                await writer.AppendAsync(source.Database.GetDbConnection(), transaction.GetDbTransaction(), audit, token);
                await transaction.RollbackAsync(token);
            }
            await using (OperationsDbContext source = await factory.CreateDbContextAsync(token))
            {
                Assert.AreEqual(0, await source.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
                await using IDbContextTransaction transaction = await source.Database.BeginTransactionAsync(token);
                await writer.AppendAsync(source.Database.GetDbConnection(), transaction.GetDbTransaction(), audit, token);
                await transaction.CommitAsync(token);
            }
            await using (OperationsDbContext source = await factory.CreateDbContextAsync(token))
            {
                Guid id = await source.Database.SqlQuery<Guid>($"SELECT MessageId AS [Value] FROM scheduling.Outbox").SingleAsync(token);
                string payload = await source.Database.SqlQuery<string>($"SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token);
                Infrastructure.Messaging.ServiceEvent? outgoing = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(payload);
                Assert.IsNotNull(outgoing);
                Assert.AreEqual(OperationAuditWork.Kind, outgoing.Kind);
                ServiceWork delivery = new(outgoing.Kind, outgoing.Payload, id.ToString("D"));
                await handler.ExecuteAsync(delivery, token);
                await handler.ExecuteAsync(delivery, token);
            }
            OperationAuditQuery query = new(audit.OccurredAt.AddMinutes(-1), audit.OccurredAt.AddMinutes(1));
            OperationAuditPage auditPage = await new OperationAuditQueryService(factory).QueryGroupsAsync(query, token);
            Assert.AreEqual(audit.ActorId, auditPage.Items.Single().ActorId);
        }, context.CancellationToken);

    private sealed class EventType : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
