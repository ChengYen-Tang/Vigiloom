using Microsoft.EntityFrameworkCore;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostDataMigrationTests(TestContext context)
{
    [TestMethod]
    public Task LegacyAgentStateIsSplitAndReceiptsArePreserved() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> sourceOptions = Options(source.ConnectionString);
            DbContextOptions<HostMonitoringDbContext> targetOptions = Options(target.ConnectionString);
            await using (HostMonitoringDbContext db = new(sourceOptions)) await db.Database.MigrateAsync(token);
            await using (HostMonitoringDbContext db = new(targetOptions)) await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid agent = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7(); Guid batch = Guid.CreateVersion7(); Guid message = Guid.CreateVersion7();
            await using (HostMonitoringDbContext db = new(sourceOptions))
            {
                HostAgentStatus status = new(agent, device, 4, now.AddDays(-1));
                status.RecordHeartbeat(now); status.BeginQueueSession(Guid.CreateVersion7()); status.RecordQueueStatus(7, null, null, now);
                db.AgentStatuses.Add(status);
                db.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = device, DeviceGeneration = 4,
                    ReplayClockFloor = now.AddMinutes(-30), ReplayCleanedBefore = now.AddHours(-1), InboxDeletedTotal = 3 });
                db.ReceivedBatches.Add(new ReceivedBatch(agent, batch, new byte[32], now, now, 1, 42, now, now.AddDays(1)));
                db.HostLogMessageIds.Add(new HostLogMessageId { AgentId = agent, MessageId = message, ReceivedAt = now });
                await db.SaveChangesAsync(token);
                // Build the old shared Agent row from the two current owner-specific states.
                await db.Database.ExecuteSqlRawAsync("""
                    DECLARE @columns nvarchar(max);
                    SELECT @columns = STRING_AGG(CAST('s.' + QUOTENAME(s.name) AS nvarchar(max)), ',')
                    FROM sys.columns s WHERE s.object_id = OBJECT_ID('agent.HostAgentStatuses')
                      AND s.system_type_id <> 189 AND NOT EXISTS
                        (SELECT 1 FROM sys.columns i WHERE i.object_id = OBJECT_ID('agent.HostInboxStates') AND i.name = s.name);
                    DECLARE @sql nvarchar(max) = N'SELECT i.*,' + @columns + N' INTO agent.Agents FROM agent.HostInboxStates i JOIN agent.HostAgentStatuses s ON s.Id = i.Id';
                    EXEC sp_executesql @sql;
                    EXEC sp_rename 'agent.HostLogMessageIds', 'HostLogs';
                    """, token);
            }
            await HostMonitoringDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token);
            await using (HostMonitoringDbContext db = new(targetOptions))
            {
                HostInboxState inbox = await db.InboxStates.SingleAsync(token);
                HostAgentStatus status = await db.AgentStatuses.SingleAsync(token);
                Assert.AreEqual(agent, inbox.Id); Assert.AreEqual(device, inbox.DeviceId); Assert.AreEqual(4L, inbox.DeviceGeneration);
                Assert.AreEqual(now.AddMinutes(-30), inbox.ReplayClockFloor); Assert.AreEqual(3L, inbox.InboxDeletedTotal);
                Assert.AreEqual(agent, status.Id); Assert.AreEqual(device, status.DeviceId); Assert.AreEqual(now, status.LastHeartbeatAt);
                Assert.AreEqual(7L, status.QueueReportSequence);
                ReceivedBatch receipt = await db.ReceivedBatches.SingleAsync(token);
                Assert.AreEqual(batch, receipt.BatchId); Assert.AreEqual(now.AddDays(1), receipt.RetainUntil);
                Assert.IsTrue(await db.HostLogMessageIds.AnyAsync(x => x.AgentId == agent && x.MessageId == message, token));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => HostMonitoringDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
        }, outer), context.CancellationToken);

    private static DbContextOptions<HostMonitoringDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
}
