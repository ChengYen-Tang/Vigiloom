using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostDeviceDeletionTests(TestContext context)
{
    [TestMethod]
    public Task RemovesOnlyOwnedDataAndKeepsThresholdAuditReadableAfterRedelivery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            RegisteredAgentIdentity target = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RegisteredAgentIdentity sibling = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid actor = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            db.Add(new AgentSetting { DeviceId = null, UpdatedBy = actor, UpdatedAt = now });
            foreach (RegisteredAgentIdentity agent in new[] { target, sibling })
            {
                db.Add(new AgentSetting { DeviceId = agent.DeviceId, UpdatedBy = actor, UpdatedAt = now });
                db.InboxStates.Add(new HostInboxState { Id = agent.AgentId, DeviceId = agent.DeviceId, DeviceGeneration = 1 });
                db.HostMetrics.Add(new HostMetric(agent.AgentId, Guid.CreateVersion7(), 0,
                    new(Guid.CreateVersion7(), now, AgentMetricKind.CpuCorePercent, "cpu", "core0", 50), now));
            }
            await db.SaveChangesAsync(token);
            HostMonitoringThresholds thresholds = new(factory, TimeProvider.System);
            HostMetricThresholdView? threshold = await thresholds.UpdateAsync(target.DeviceId, target.AgentId,
                AgentMetricKind.CpuCorePercent, "cpu", "core0", new(true, HostMetricComparison.AtLeast, 80, 60, ""), actor, token);
            Assert.IsNotNull(threshold);
            // Rows created before the audit gained a series snapshot must survive deletion as well.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE agent.HostMetricThresholdAudits SET AgentId=NULL, Kind=NULL, Source=NULL, Dimension=NULL WHERE ThresholdId={threshold.Id}", token);
            DeviceDeleted deletion = new(target.DeviceId, []);
            await HostDeviceDeletion.ExecuteAsync(db, deletion, token);
            await HostDeviceDeletion.ExecuteAsync(db, new(target.DeviceId, [target.AgentId]), token);

            Assert.AreEqual(sibling.AgentId, await db.HostMetrics.Select(x => x.AgentId).SingleAsync(token));
            Assert.AreEqual(sibling.AgentId, await db.InboxStates.Select(x => x.Id).SingleAsync(token));
            Assert.AreSequenceEqual(new Guid?[] { null, sibling.DeviceId },
                await db.Set<AgentSetting>().Select(x => x.DeviceId).ToArrayAsync(token), SequenceOrder.InAnyOrder);
            Assert.IsFalse(await db.Set<HostMetricThreshold>().AnyAsync(token));
            HostHeartbeat heartbeat = new(factory, TimeProvider.System);
            Assert.AreEqual(AgentIdentityStatus.Invalid, await heartbeat.RecordAsync(target, null, token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(sibling, null, token));
            AuditFeedPage feed = await new HostAuditFeed(factory).QueryAsync(AuditFeedSource.HostMetricThresholds,
                new(now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)), token);
            AuditFeedEntry entry = feed.Items.Single();
            Assert.AreEqual(actor, entry.ActorId);
            Assert.AreEqual(target.DeviceId, entry.SubjectId);
            Assert.AreEqual(AuditFeedAction.HostMetricThresholdChanged, entry.Action);
            Assert.AreEqual(new HostMetricThresholdAuditDetails(threshold.Id, target.AgentId, (int)threshold.Kind, "cpu",
                "core0", true, (int)threshold.Comparison, 80, 60, threshold.Version), entry.MetricThreshold);
        }, context.CancellationToken);
}
