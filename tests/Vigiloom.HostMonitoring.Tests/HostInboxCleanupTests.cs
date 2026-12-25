using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostInboxCleanupTests(TestContext context)
{
    [TestMethod]
    public Task RemovesOnlyIdentitiesAbsentFromOperationsAndSkipsPendingAgents() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            Guid agent = Guid.CreateVersion7();
            Guid pendingAgent = Guid.CreateVersion7();
            Guid retained = Guid.CreateVersion7();
            Guid removed = Guid.CreateVersion7();
            Guid pendingId = Guid.CreateVersion7();
            Guid recent = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.InboxStates.AddRange(new HostInboxState { Id = agent, DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 },
                    new HostInboxState { Id = pendingAgent, DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 });
                db.HostLogMessageIds.AddRange(new HostLogMessageId { AgentId = agent, MessageId = retained, ReceivedAt = now },
                    new HostLogMessageId { AgentId = agent, MessageId = recent, ReceivedAt = now.AddDays(1) },
                    new HostLogMessageId { AgentId = agent, MessageId = removed, ReceivedAt = now },
                    new HostLogMessageId { AgentId = pendingAgent, MessageId = pendingId, ReceivedAt = now });
                for (int i = 0; i < 1000; i++)
                    db.HostLogMessageIds.Add(new HostLogMessageId { AgentId = agent, MessageId = Guid.CreateVersion7(), ReceivedAt = now });
                ReceivedBatch? receipt = new(pendingAgent, Guid.CreateVersion7(), new byte[32], now, now, 1, 1);
                db.ReceivedBatches.Add(receipt);
                db.Entry(receipt).Property("PendingDelivery").CurrentValue = true;
                await db.SaveChangesAsync(token);
            }
            ExistingLogIds reader = new(retained);
            Assert.AreEqual(1001, await new HostLogIdentityCleanup(factory, reader).RunAsync(now.AddDays(1), token));
            Assert.AreEqual(1002, reader.Requested);
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            Assert.IsTrue(await snapshot.HostLogMessageIds.AnyAsync(x => x.MessageId == retained, token));
            Assert.IsFalse(await snapshot.HostLogMessageIds.AnyAsync(x => x.MessageId == removed, token));
            Assert.IsTrue(await snapshot.HostLogMessageIds.AnyAsync(x => x.MessageId == pendingId, token));
            Assert.IsTrue(await snapshot.HostLogMessageIds.AnyAsync(x => x.MessageId == recent, token));
        }, context.CancellationToken);

    [TestMethod]
    public Task PendingDeliveryStartedDuringLookupProtectsOnlyItsAgent() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            Guid pending = Guid.CreateVersion7();
            Guid other = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                foreach (Guid agentId in new[] { pending, other })
                {
                    db.InboxStates.Add(new HostInboxState { Id = agentId, DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 });
                    db.HostLogMessageIds.Add(new HostLogMessageId { AgentId = agentId, MessageId = Guid.CreateVersion7(), ReceivedAt = now });
                }
                await db.SaveChangesAsync(token);
            }
            HostLogIdentityCleanup cleanup = new(factory, new StartDelivery(factory, pending));
            Assert.AreEqual(1, await cleanup.RunAsync(now.AddDays(1), token));
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(pending, (await snapshot.HostLogMessageIds.SingleAsync(token)).AgentId);
        }, context.CancellationToken);

    private sealed class StartDelivery(IDbContextFactory<HostMonitoringDbContext> factory, Guid pending) : IHostLogIdentities
    {
        public async Task<IReadOnlyCollection<Guid>> ExistingAsync(Guid agentId, IReadOnlyCollection<Guid> messageIds, CancellationToken token)
        {
            if (agentId != pending) return [];
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ReceivedBatch receipt = new(agentId, Guid.CreateVersion7(), new byte[32], now, now, 1, 1);
            db.ReceivedBatches.Add(receipt);
            db.Entry(receipt).Property("PendingDelivery").CurrentValue = true;
            await db.SaveChangesAsync(token);
            return [];
        }
    }

    private sealed class ExistingLogIds(Guid retained) : IHostLogIdentities
    {
        public int Requested { get; private set; }
        public Task<IReadOnlyCollection<Guid>> ExistingAsync(Guid agentId, IReadOnlyCollection<Guid> messageIds, CancellationToken token)
        {
            Requested += messageIds.Count;
            return Task.FromResult<IReadOnlyCollection<Guid>>(messageIds.Contains(retained) ? [retained] : []);
        }
    }

    [TestMethod]
    public Task RemovesExpiredReceiptsAndPreservesReplayFence() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            Guid agent = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset old = now.AddDays(-40);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                AgentReplayPolicy policy = new();
                policy.InitializeFresh(old);
                policy.BeginCleanupCutover(old);
                db.ReplayPolicies.Add(policy);
                db.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 });
                ReceivedBatch accepted = new(agent, Guid.CreateVersion7(), new byte[32], old, old, 1, 20, old.AddMinutes(1), old.AddDays(7));
                ReceivedBatch? pending = new(agent, Guid.CreateVersion7(), new byte[32], old, old, 1, 30, old.AddMinutes(1), old.AddDays(7));
                ReceivedBatch recent = new(agent, Guid.CreateVersion7(), new byte[32], now, now, 1, 40, now, now.AddDays(7));
                ReceivedBatch security = new(agent, Guid.CreateVersion7(), new byte[32], old, old, 1, 50, old.AddMinutes(1), old.AddDays(7));
                db.ReceivedBatches.AddRange(accepted, pending, recent, security);
                db.HostSecurityBatches.Add(new HostSecurityBatch { AgentId = agent, BatchId = security.BatchId, DeviceId = Guid.CreateVersion7(),
                    DeviceGeneration = 1, Kind = "inventory", Payload = [1], ReceivedAt = old });
                db.Entry(pending).Property("PendingDelivery").CurrentValue = true;
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(2, await new HostInboxCleanup(factory).RunAsync(token));
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(2, await snapshot.ReceivedBatches.CountAsync(token));
            HostInboxState state = await snapshot.InboxStates.SingleAsync(token);
            Assert.AreEqual(2L, state.InboxDeletedTotal);
            Assert.IsNotNull(state.ReplayCleanedBefore);
            await snapshot.HostSecurityBatches.ExecuteDeleteAsync(token);
            Assert.AreEqual(1, await new HostInboxCleanup(factory).RunAsync(token));
        }, context.CancellationToken);
}
