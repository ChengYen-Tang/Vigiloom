using System.Data.Common;
using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Application.Line;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Retention;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Retention;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AuditRetentionSqlTests(TestContext context)
{
    [AssemblyCleanup] public static void Cleanup() => SqlTestDatabase.CompleteRun();

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task PreviewUpdateAndCleanupPreserveRecentAudit() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext setup = new(options)) await setup.Database.MigrateAsync(token);
            await using (SchedulingDbContext setup = new(new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options)) await setup.Database.MigrateAsync(token);
            PooledDbContextFactory<OperationsDbContext> factory = new(options);
            EphemeralDataProtectionProvider protection = new();
            IAuditRetentionSource[] sources = [];
            AuditRetentionSettings settings = new(factory, new OperationAuditWriter(), protection, sources);
            AuditRetentionSnapshot initial = await settings.GetAsync(token);
            Assert.AreEqual(365, initial.Days);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid actor = Guid.CreateVersion7();
            Guid resource = Guid.CreateVersion7();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.AuditEvents (ActorId, ResourceId, OccurredAt, Kind, Details) VALUES ({actor}, {resource}, {now.AddDays(-40)}, {1}, {"{}"}), ({actor}, {resource}, {now.AddDays(-10)}, {1}, {"{}"})", token);
            }
            AuditRetentionPreview? preview = await settings.PreviewAsync(new(30, initial.Version), actor, token);
            Assert.IsNotNull(preview);
            Assert.AreEqual(1L, preview.AffectedRecords);
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(new(30, initial.Version, null), actor, token));
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(new(30, initial.Version, preview.ConfirmationToken), Guid.CreateVersion7(), token));
            AuditRetentionSnapshot? saved = await settings.UpdateAsync(new(30, initial.Version, preview.ConfirmationToken), actor, token);
            Assert.IsNotNull(saved);
            Assert.AreEqual(30, saved.Days);
            Assert.IsNull(await settings.UpdateAsync(new(30, initial.Version, preview.ConfirmationToken), actor, token));
            OperationAuditQueryService audit = new(factory);
            OperationAuditPage? before = await audit.QueryAuditRetentionAsync(new(now.AddDays(-1), now.AddDays(1)), token);
            Assert.AreEqual(30, before.Items.Single(x => x.AuditRetention is not null).AuditRetention!.CurrentDays);
            Assert.IsEmpty((await audit.QueryAsync(new(now.AddDays(-1), now.AddDays(1)), token)).Items);
            AuditRetentionPreview? next = await settings.PreviewAsync(new(20, saved.Version), actor, token);
            Assert.IsNotNull(next);
            AuditRetentionSettings failing = new(factory, new FailingAuditWriter(), protection, sources);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(new(20, saved.Version, next.ConfirmationToken), actor, token));
            Assert.AreEqual(saved, await settings.GetAsync(token));
            Assert.AreEqual(1L, await new AuditRetentionCleanup(factory, settings, sources).RunAsync(token));
            await using OperationsDbContext verify = await factory.CreateDbContextAsync(token);
            int count = await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.AuditEvents").SingleAsync(token);
            Assert.AreEqual(2, count);
        }, context.CancellationToken);

    [TestMethod]
    public Task AlertCleanupPreservesOpenEpisodesAndPendingDelivery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext setup = new(options)) await setup.Database.MigrateAsync(token);
            await using (SchedulingDbContext setup = new(new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options)) await setup.Database.MigrateAsync(token);
            PooledDbContextFactory<OperationsDbContext> factory = new(options);
            IAuditRetentionSource[] sources = [];
            AuditRetentionSettings settings = new(factory, new OperationAuditWriter(), new EphemeralDataProtectionProvider(), sources);
            AuditRetentionSnapshot original = await settings.GetAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow; DateTimeOffset old = now.AddDays(-40); DateTimeOffset recent = now.AddDays(-10);
            Guid openPing = Guid.CreateVersion7(); Guid closedPing = Guid.CreateVersion7();
            Guid openService = Guid.CreateVersion7(); Guid closedService = Guid.CreateVersion7();
            Guid expiredNotice = Guid.CreateVersion7(); Guid queuedNotice = Guid.CreateVersion7();
            Guid pendingNotice = Guid.CreateVersion7(); Guid recentNotice = Guid.CreateVersion7();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.PingAlerts (Id, DeviceId, Target, OpenedAt, RecoveredAt) VALUES ({openPing}, {Guid.CreateVersion7()}, {"a"}, {old}, {null}), ({closedPing}, {Guid.CreateVersion7()}, {"b"}, {old}, {old})", token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.PingAlertEvents (MessageId, AlertId, Generation, OccurredAt, IsRecovery, DeviceName, GroupsJson) VALUES ({Guid.CreateVersion7()}, {openPing}, {1}, {old}, {false}, {"a"}, {"[]"}), ({Guid.CreateVersion7()}, {closedPing}, {1}, {old}, {true}, {"b"}, {"[]"})", token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.ServiceHealthAlerts (Id, TargetId, ServiceId, State, OpenedAt, RecoveredAt) VALUES ({openService}, {Guid.CreateVersion7()}, {Guid.CreateVersion7()}, {1}, {old}, {null}), ({closedService}, {Guid.CreateVersion7()}, {Guid.CreateVersion7()}, {0}, {old}, {old})", token);
                foreach ((Guid id, DateTimeOffset at) in new[] { (expiredNotice, old), (queuedNotice, old), (pendingNotice, old), (recentNotice, recent) })
                    await db.Database.ExecuteSqlAsync($"INSERT INTO operations.Notifications (Id, MessageId, Source, OccurredAt, Title, Detail) VALUES ({id}, {Guid.CreateVersion7()}, {"ping"}, {at}, {"title"}, {"detail"})", token);
                long cursor = await db.Database.SqlQuery<long>($"SELECT RowId AS [Value] FROM operations.Notifications WHERE Id = {queuedNotice}").SingleAsync(token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.LineSettings (Id, Slot, Enabled, LastNotificationRowId) VALUES ({Guid.CreateVersion7()}, {1}, {true}, {cursor})", token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO operations.LineDeliveries (Id, NotificationId, GroupId, Recipient, Text, CreatedAt) VALUES ({Guid.CreateVersion7()}, {queuedNotice}, {Guid.CreateVersion7()}, {"group"}, {"pending"}, {old})", token);
            }
            Guid actor = Guid.CreateVersion7();
            AuditRetentionPreview? preview = await settings.PreviewAsync(new(30, original.Version), actor, token);
            Assert.IsNotNull(preview);
            Assert.AreEqual(2L, preview.AlertEpisodes); Assert.AreEqual(2L, preview.Notifications);
            Assert.IsNotNull(await settings.UpdateAsync(new(30, original.Version, preview.ConfirmationToken), actor, token));
            Assert.AreEqual(4L, await new AuditRetentionCleanup(factory, settings, sources).RunAsync(token));
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.PingAlerts WHERE Id = {openPing}").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.PingAlertEvents WHERE AlertId = {closedPing}").SingleAsync(token));
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.ServiceHealthAlerts WHERE Id = {openService}").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.ServiceHealthAlerts WHERE Id = {closedService}").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.Notifications WHERE Id = {expiredNotice}").SingleAsync(token));
                Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.Notifications").SingleAsync(token));
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.LineDeliveries WHERE NotificationId = {queuedNotice} AND CompletedAt IS NULL").SingleAsync(token));
                await db.Database.ExecuteSqlAsync($"UPDATE operations.LineDeliveries SET CompletedAt = {now} WHERE NotificationId = {queuedNotice}", token);
                await db.Database.ExecuteSqlAsync($"UPDATE operations.LineSettings SET LastNotificationRowId = (SELECT MAX(RowId) FROM operations.Notifications)", token);
            }
            Assert.AreEqual(1L, await new AuditRetentionCleanup(factory, settings, sources).RunAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task BackgroundCleanupKeepsActiveWorkAndRemovesExpiredTerminalDeliveries() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext setup = new(options)) await setup.Database.MigrateAsync(token);
            await using (SchedulingDbContext setup = new(new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options)) await setup.Database.MigrateAsync(token);
            PooledDbContextFactory<OperationsDbContext> factory = new(options);
            IAuditRetentionSource[] sources = [];
            AuditRetentionSettings settings = new(factory, new OperationAuditWriter(), new EphemeralDataProtectionProvider(), sources);
            AuditRetentionSnapshot policy = await settings.GetAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow; DateTimeOffset old = now.AddDays(-40);
            Guid queued = Guid.CreateVersion7(); Guid leased = Guid.CreateVersion7(); Guid completed = Guid.CreateVersion7();
            Guid failed = Guid.CreateVersion7(); Guid recentFailed = Guid.CreateVersion7();
            Guid temporalCompleted = Guid.CreateVersion7(); Guid temporalPending = Guid.CreateVersion7();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                foreach ((Guid id, int state, DateTimeOffset at) in new[] { (queued, 0, old), (leased, 1, old), (completed, 2, old), (failed, 3, old), (recentFailed, 3, now) })
                {
                    DateTimeOffset? finished = state == 2 ? at : (DateTimeOffset?)null;
                    await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, LastAttemptAt, CompletedAt) VALUES ({id}, {"line.push.v1"}, {"{}"}, {old}, {old}, {state}, {1}, {at}, {finished})", token);
                    await db.Database.ExecuteSqlAsync($"INSERT INTO operations.LineDeliveries (Id, GroupId, Recipient, Text, CreatedAt, CompletedAt) VALUES ({id}, {Guid.CreateVersion7()}, {"group"}, {"message"}, {old}, {finished})", token);
                }
                await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, LastAttemptAt, CompletedAt) VALUES ({temporalCompleted}, {"temporal.service-work"}, {"{}"}, {old}, {old}, {2}, {1}, {old}, {old}), ({temporalPending}, {"temporal.service-work"}, {"{}"}, {old}, {old}, {0}, {1}, {old}, {null})", token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.WorkReceipts (MessageId, PayloadHash, Result, CompletedAt) VALUES ({temporalCompleted}, {new byte[32]}, {"ok"}, {old})", token);
            }
            LineDeliveryStatus status = new(factory);
            Assert.AreEqual("failed", (await status.GetAsync(failed, token))?.Status);
            Guid actor = Guid.CreateVersion7();
            AuditRetentionPreview? preview = await settings.PreviewAsync(new(30, policy.Version), actor, token);
            Assert.IsNotNull(preview); Assert.AreEqual(3L, preview.BackgroundJobs);
            Assert.IsNotNull(await settings.UpdateAsync(new(30, policy.Version, preview.ConfirmationToken), actor, token));
            Assert.AreEqual(3L, await new AuditRetentionCleanup(factory, settings, sources).RunAsync(token));
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE MessageId = {temporalCompleted}").SingleAsync(token));
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE MessageId = {temporalPending}").SingleAsync(token));
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts WHERE MessageId = {temporalCompleted}").SingleAsync(token));
            }
            Assert.IsNull(await status.GetAsync(completed, token)); Assert.IsNull(await status.GetAsync(failed, token));
            Assert.AreEqual("pending", (await status.GetAsync(queued, token))?.Status);
            Assert.AreEqual("pending", (await status.GetAsync(leased, token))?.Status);
            Assert.AreEqual("failed", (await status.GetAsync(recentFailed, token))?.Status);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task LineCanQueueWhileRetentionWaitsForAnotherService(bool preview) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Notification notice = new() { MessageId = Guid.CreateVersion7(), Source = "ping", OccurredAt = DateTimeOffset.UtcNow,
                Title = "Offline", Detail = "One device is unavailable" };
            await using (OperationsDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.AddRange(new LineSettings { Enabled = true, AggregationSeconds = 0 },
                    new LineGroup { ExternalId = "test-group", Approved = true, LastSeenAt = notice.OccurredAt }, notice);
                await setup.SaveChangesAsync(token);
            }
            await using (SchedulingDbContext setup = new(new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options)) await setup.Database.MigrateAsync(token);

            PooledDbContextFactory<OperationsDbContext> factory = new(options);
            WaitingHistoryHandler remote = new();
            using HttpClient client = new(remote) { BaseAddress = new Uri("http://work-history.test") };
            IBackgroundHistorySource[] histories = [new RemoteWorkHistory(client)];
            AuditRetentionSettings settings = new(factory, new OperationAuditWriter(), new EphemeralDataProtectionProvider(), [], histories);
            AuditRetentionSnapshot policy = await settings.GetAsync(token);
            LineDeliveryQueue queue = new(factory, new OutboxWriter([new LineOutboxType()]), TimeProvider.System);

            Task retention = preview
                ? settings.PreviewAsync(new(30, policy.Version), Guid.CreateVersion7(), token)
                : new AuditRetentionCleanup(factory, settings, [], histories).RunAsync(token);
            Task? enqueued = null;
            try
            {
                await remote.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                Stopwatch timer = Stopwatch.StartNew();
                enqueued = queue.EnqueueNewAsync(token);
                await enqueued.WaitAsync(TimeSpan.FromSeconds(5), token);
                context.WriteLine($"LINE queue committed in {timer.Elapsed.TotalMilliseconds:F0} ms while the remote service was still waiting.");
                await using OperationsDbContext verify = new(options);
                Assert.AreEqual(notice.Id, await verify.Set<LineDelivery>().Select(delivery => delivery.NotificationId).SingleAsync(token));
            }
            finally
            {
                remote.Release.TrySetResult();
                await retention;
                if (enqueued is not null) await enqueued;
            }
        }, context.CancellationToken);

    private sealed class WaitingHistoryHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage { Content = JsonContent.Create(new BackgroundHistoryResult("other/service", 0)) };
        }
    }

    private sealed class LineOutboxType : IOutboxHandler
    {
        public string MessageType => LineDeliveryHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This test only queues notifications.");
    }

    private sealed class FailingAuditWriter : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated audit write failure.");
    }

}
