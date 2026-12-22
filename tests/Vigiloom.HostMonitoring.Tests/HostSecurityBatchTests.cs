using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;
using System.Text.Json;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostSecurityBatchTests(TestContext context)
{
    [TestMethod]
    public Task CombinesInventoryChunksWhileUnrelatedDeliveryIsLocked() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            HostSecurityWorkWriter writer = new(new EventOutbox(new OutboxWriter([new EventHandler()])));
            HostObservationReceiver receiver = new(factory, TimeProvider.System, security: writer);
            RegisteredAgentIdentity other = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RegisteredAgentIdentity agent = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryEntry[] firstItems = [new("a", "First package", "1", "x64")];
            InventoryEntry[] secondItems = [new("b", "Second package", "1", "x64")];
            (int Bytes, byte[] Digest) first = InventoryDigest.MeasureChunk(firstItems);
            (int Bytes, byte[] Digest) second = InventoryDigest.MeasureChunk(secondItems);
            InventoryChunk chunk = new(InventoryChunkCodec.SchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg, now, InventoryOutcome.Complete,
                0, 2, 2, first.Bytes + second.Bytes, InventoryDigest.Combine([first.Digest, second.Digest]), firstItems);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(other, InventoryChunkCodec.Serialize(chunk), token));
            InventoryChunk agentFirst = chunk with { BatchId = Guid.CreateVersion7(), SnapshotId = Guid.CreateVersion7() };
            InventoryChunk agentSecond = agentFirst with { BatchId = Guid.CreateVersion7(), ChunkIndex = 1, Items = secondItems };

            await using HostMonitoringDbContext locked = await factory.CreateDbContextAsync(token);
            Guid? otherDelivery = await locked.HostSecurityBatches.Where(batch => batch.AgentId == other.AgentId)
                .Select(batch => batch.InventoryDeliveryId).SingleAsync(token);
            Assert.IsNotNull(otherDelivery);
            await locked.Database.ExecuteSqlAsync($"""
                UPDATE scheduling.Outbox SET AvailableAt = DATEADD(minute, 3, SYSDATETIMEOFFSET())
                WHERE MessageId = {otherDelivery.Value}
                """, token);
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await locked.Database.BeginTransactionAsync(token))
            {
                Assert.AreEqual(1, await locked.Database.ExecuteSqlAsync($"""
                    UPDATE scheduling.Outbox WITH (ROWLOCK) SET Attempts = Attempts + 1
                    WHERE MessageId = {otherDelivery.Value}
                    """, token));
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                Assert.AreEqual(BatchReceiptStatus.Accepted,
                    await receiver.ReceiveAsync(agent, InventoryChunkCodec.Serialize(agentFirst), deadline.Token));
                await using HostMonitoringDbContext projection = await factory.CreateDbContextAsync(deadline.Token);
                // Keep the batching window open while the test checks receipt and dispatch independently.
                await projection.Database.ExecuteSqlAsync($"""
                    UPDATE scheduling.Outbox SET AvailableAt = DATEADD(minute, 3, SYSDATETIMEOFFSET())
                    WHERE MessageId = (SELECT InventoryDeliveryId FROM agent.HostSecurityBatches WHERE AgentId = {agent.AgentId})
                    """, deadline.Token);
                Assert.AreEqual(BatchReceiptStatus.Accepted,
                    await receiver.ReceiveAsync(agent, InventoryChunkCodec.Serialize(agentSecond), deadline.Token));
                await transaction.RollbackAsync(token);
            }
            Guid?[] deliveries = await locked.HostSecurityBatches.Where(batch => batch.AgentId == agent.AgentId)
                .Select(batch => batch.InventoryDeliveryId).ToArrayAsync(token);
            Assert.HasCount(2, deliveries);
            Assert.IsNotNull(deliveries[0]);
            Assert.AreEqual(deliveries[0], deliveries[1]);
            Assert.AreNotEqual(otherDelivery, deliveries[0]);
        }, context.CancellationToken);

    [TestMethod]
    public Task CommitsReceiptPayloadAndDeliveryTogether() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                AgentReplayPolicy policy = new();
                policy.InitializeFresh(now);
                policy.BeginCleanupCutover(now);
                db.ReplayPolicies.Add(policy);
                await db.SaveChangesAsync(token);
            }
            await using (SchedulingDbContext scheduling = new(schedulingOptions)) await scheduling.Database.MigrateAsync(token);
            HostSecurityWorkWriter writer = new(new EventOutbox(new OutboxWriter([new EventHandler()])));
            HostObservationReceiver receiver = new(factory, TimeProvider.System, security: writer);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            InventoryEntry[] firstItems = [new("a", "First package", "1", "x64")];
            InventoryEntry[] laterItems = [new("b", "Second package", "1", "x64")];
            (int Bytes, byte[] Digest) first = InventoryDigest.MeasureChunk(firstItems);
            (int Bytes, byte[] Digest) later = InventoryDigest.MeasureChunk(laterItems);
            InventoryChunk chunk = new(InventoryChunkCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc,
                Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg, nowUtc, InventoryOutcome.Complete,
                0, 2, 2, first.Bytes + later.Bytes, InventoryDigest.Combine([first.Digest, later.Digest]), firstItems);
            byte[] payload = InventoryChunkCodec.Serialize(chunk);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, payload, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await receiver.ReceiveAsync(identity, payload, token));
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                HostSecurityBatch stored = await db.HostSecurityBatches.SingleAsync(token);
                Assert.AreSequenceEqual(payload, stored.Payload);
                Assert.AreEqual(chunk.BatchId, stored.BatchId);
                Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
                Assert.AreEqual(EventOutboxHandler.Type, await db.Database.SqlQueryRaw<string>("SELECT MessageType AS [Value] FROM scheduling.Outbox").SingleAsync(token));
                ServiceEvent message = JsonSerializer.Deserialize<ServiceEvent>(await db.Database.SqlQueryRaw<string>(
                    "SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token))!;
                Assert.AreEqual(nameof(HostInventoryDelivery), message.Kind);
                Assert.AreEqual(stored.InventoryDeliveryId, message.Id);
            }
            HostObservationReceiver failing = new(factory, TimeProvider.System, security: new FailingWriter());
            InventoryChunk failed = chunk with { BatchId = Guid.CreateVersion7() };
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ReceiveAsync(identity, InventoryChunkCodec.Serialize(failed), token));
            await using HostMonitoringDbContext check = await factory.CreateDbContextAsync(token);
            Assert.IsFalse(await check.ReceivedBatches.AnyAsync(x => x.BatchId == failed.BatchId, token));
            Assert.IsFalse(await check.HostSecurityBatches.AnyAsync(x => x.BatchId == failed.BatchId, token));
            Assert.AreEqual(1, await check.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            // A retry in backoff can follow publication where only the confirmation was lost.
            await check.Database.ExecuteSqlRawAsync("""
                UPDATE scheduling.Outbox SET Attempts = 1,
                    AvailableAt = DATEADD(minute, 1, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE State = 0
                """, token);
            InventoryChunk second = chunk with { BatchId = Guid.CreateVersion7(), ChunkIndex = 1, Items = laterItems };
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, InventoryChunkCodec.Serialize(second), token));
            Assert.AreEqual(2, await check.HostSecurityBatches.Select(x => x.InventoryDeliveryId).Distinct().CountAsync(token));
            DateTimeOffset old = nowUtc.AddDays(-40);
            await check.Database.ExecuteSqlAsync($"UPDATE scheduling.Outbox SET State = 2, CompletedAt = {old}", token);
            Guid pendingId = Guid.CreateVersion7();
            await check.Database.ExecuteSqlAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({pendingId}, N'rabbitmq.service-event', N'{{}}', {old}, {old}, 0, 0)", token);
            Assert.AreEqual(2, await new HostWorkRetention(factory, new RetentionDays()).RunAsync(token));
            Assert.AreEqual(1, await check.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE State = 0").SingleAsync(token));
            IMigrator migrator = check.GetService<IMigrator>();
            const string previousMigration = "20261208130458_FixedHostMetricRetention";
            SqlException blocked = await Assert.ThrowsExactlyAsync<SqlException>(() => migrator.MigrateAsync(previousMigration, token));
            Assert.AreEqual(51000, blocked.Number);
            Assert.AreEqual(2, await check.HostSecurityBatches.CountAsync(x => x.InventoryDeliveryId != null, token));
            await check.HostSecurityBatches.ExecuteDeleteAsync(token);
            await migrator.MigrateAsync(previousMigration, token);
        }, context.CancellationToken);

    [TestMethod]
    public Task StartReceiptAndSecurityDeliveryCommitTogether() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                AgentReplayPolicy policy = new();
                policy.InitializeFresh(now);
                policy.BeginCleanupCutover(now);
                db.ReplayPolicies.Add(policy);
                await db.SaveChangesAsync(token);
            }
            await using (SchedulingDbContext scheduling = new(schedulingOptions)) await scheduling.Database.MigrateAsync(token);
            HostSecurityWorkWriter writer = new(new EventOutbox(new OutboxWriter([new EventHandler()])));
            HostObservationReceiver receiver = new(factory, TimeProvider.System, security: writer);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            YaraStartBatch start = new(YaraStartBatchCodec.SchemaVersion, Guid.CreateVersion7(), DateTimeOffset.UtcNow, Guid.CreateVersion7());
            byte[] payload = YaraStartBatchCodec.Serialize(start);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, payload, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await receiver.ReceiveAsync(identity, payload, token));
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                Assert.AreEqual(1, await db.ReceivedBatches.CountAsync(token));
                Assert.AreEqual(0, await db.HostSecurityBatches.CountAsync(token));
                string? work = await db.Database.SqlQueryRaw<string>("SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token);
                Infrastructure.Messaging.ServiceEvent? request = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(work)!;
                YaraScanStarted delivered = JsonSerializer.Deserialize<YaraScanStarted>(request.Payload)!;
                Assert.AreEqual(nameof(YaraScanStarted), request.Kind);
                Assert.AreEqual(start.ScanId, delivered.ScanId);
                Assert.AreEqual(identity.AgentId, delivered.AgentId);
                Assert.AreEqual(identity.DeviceId, delivered.DeviceId);
            }
            HostObservationReceiver failing = new(factory, TimeProvider.System, security: new FailingWriter());
            YaraStartBatch failed = start with { BatchId = Guid.CreateVersion7() };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failing.ReceiveAsync(identity, YaraStartBatchCodec.Serialize(failed), token));
            await using HostMonitoringDbContext verify = await factory.CreateDbContextAsync(token);
            Assert.IsFalse(await verify.ReceivedBatches.AnyAsync(x => x.BatchId == failed.BatchId, token));
        }, context.CancellationToken);

    private sealed class FailingWriter : IHostSecurityWorkWriter
    {
        public Task WriteInventoryAsync(HostMonitoringDbContext db, Vigiloom.HostMonitoring.Domain.HostSecurityBatch batch,
            Vigiloom.Contracts.Agent.Inventory.InventoryChunk chunk, CancellationToken token) =>
            throw new InvalidOperationException("Simulated write failure.");

        public Task WriteAsync(HostMonitoringDbContext db, HostSecurityBatchReady batch, CancellationToken token) =>
            throw new InvalidOperationException("Simulated write failure.");
        public Task WriteStartAsync(HostMonitoringDbContext db, Vigiloom.Contracts.Agent.Security.YaraScanStarted started, CancellationToken token) =>
            throw new InvalidOperationException("Simulated write failure.");
    }

    private sealed class RetentionDays : IHostWorkRetentionDays
    {
        public Task<int> GetAsync(CancellationToken token) => Task.FromResult(30);
    }

    private sealed class EventHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
