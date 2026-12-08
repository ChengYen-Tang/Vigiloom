using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;
using System.Text.Json;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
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
            HostSecurityWorkWriter writer = new(new TemporalWorkWriter(new OutboxWriter([new TestOutboxHandler()])),
                new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])),
                new ConfigurationBuilder().AddInMemoryCollection().Build());
            HostObservationReceiver receiver = new(factory, TimeProvider.System, security: writer);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            InventoryChunk chunk = new(InventoryChunkCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc,
                Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg, nowUtc, InventoryOutcome.Unsupported,
                0, 1, 0, 2, SHA256.HashData("[]"u8), []);
            byte[] payload = InventoryChunkCodec.Serialize(chunk);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, payload, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await receiver.ReceiveAsync(identity, payload, token));
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                HostSecurityBatch stored = await db.HostSecurityBatches.SingleAsync(token);
                CollectionAssert.AreEqual(payload, stored.Payload);
                Assert.AreEqual(chunk.BatchId, stored.BatchId);
                Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            }
            HostObservationReceiver failing = new(factory, TimeProvider.System, security: new FailingWriter());
            InventoryChunk failed = chunk with { BatchId = Guid.CreateVersion7() };
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ReceiveAsync(identity, InventoryChunkCodec.Serialize(failed), token));
            await using HostMonitoringDbContext check = await factory.CreateDbContextAsync(token);
            Assert.IsFalse(await check.ReceivedBatches.AnyAsync(x => x.BatchId == failed.BatchId, token));
            Assert.IsFalse(await check.HostSecurityBatches.AnyAsync(x => x.BatchId == failed.BatchId, token));
            Assert.AreEqual(1, await check.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            DateTimeOffset old = nowUtc.AddDays(-40);
            await check.Database.ExecuteSqlInterpolatedAsync($"UPDATE scheduling.Outbox SET State = 2, CompletedAt = {old}", token);
            Guid pendingId = Guid.CreateVersion7();
            await check.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({pendingId}, N'temporal.service-work', N'{{}}', {old}, {old}, 0, 0)", token);
            Assert.AreEqual(1, await new HostWorkRetention(factory, new RetentionDays()).RunAsync(token));
            Assert.AreEqual(1, await check.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE State = 0").SingleAsync(token));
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
            HostSecurityWorkWriter writer = new(new TemporalWorkWriter(new OutboxWriter([new TestOutboxHandler()])),
                new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])),
                new ConfigurationBuilder().AddInMemoryCollection().Build());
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
        public Task WriteAsync(HostMonitoringDbContext db, HostSecurityBatchReady batch, CancellationToken token) =>
            throw new InvalidOperationException("Simulated write failure.");
        public Task WriteStartAsync(HostMonitoringDbContext db, Vigiloom.Contracts.Agent.Security.YaraScanStarted started, CancellationToken token) =>
            throw new InvalidOperationException("Simulated write failure.");
    }

    private sealed class RetentionDays : IHostWorkRetentionDays
    {
        public Task<int> GetAsync(CancellationToken token) => Task.FromResult(30);
    }

    private sealed class TestOutboxHandler : IOutboxHandler
    {
        public string MessageType => TemporalOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class EventHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
