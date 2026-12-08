using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.HostLogs;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Database")]
[TestCategory("Integration")]
public sealed class DeviceHistoryDeletionTests(TestContext context)
{
    [TestMethod]
    public Task DeviceRemovalKeepsSiblingNotificationsAndRejectsLateReports() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<T> Options<T>(string schema, string history = "__EFMigrationsHistory") where T : DbContext =>
                new DbContextOptionsBuilder<T>().UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(history, schema)).Options;
            await using OperationsDbContext db = new(Options<OperationsDbContext>("operations"));
            DbContextOptions<CentralLogsDbContext> logOptions = Options<CentralLogsDbContext>("logs", "__EFMigrationsHistory_CentralLogs");
            await using CentralLogsDbContext logs = new(logOptions);
            await using LogAdmissionDbContext quota = new(Options<LogAdmissionDbContext>("logquota"));
            await using SchedulingDbContext scheduling = new(Options<SchedulingDbContext>("scheduling"));
            await db.Database.MigrateAsync(token);
            await logs.Database.MigrateAsync(token);
            await quota.Database.MigrateAsync(token);
            await scheduling.Database.MigrateAsync(token);

            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            TimelineWriter timeline = new();
            OperationsWorkHandler worker = new(config, new(), new(), timeline);
            Task<string?> Deliver(string kind, object payload) => worker.ExecuteAsync(
                new ServiceWork(kind, JsonSerializer.Serialize(payload), Guid.CreateVersion7().ToString()), token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid device = Guid.CreateVersion7(), sibling = Guid.CreateVersion7(), agent = Guid.CreateVersion7();
            NotificationRequest notice = new(Guid.CreateVersion7(), "ioc", now, "Alert", "target", device);
            NotificationRequest other = notice with { MessageId = Guid.CreateVersion7(), ResourceId = sibling, Detail = "sibling" };
            await Deliver(NotificationWork.Kind, notice);
            await Deliver(NotificationWork.Kind, other);
            Guid first = await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM operations.Notifications WHERE MessageId={notice.MessageId}").SingleAsync(token);
            Guid second = await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM operations.Notifications WHERE MessageId={other.MessageId}").SingleAsync(token);
            string original = "Alert\ntarget\n\nAlert\nsibling";
            Guid pending = Guid.CreateVersion7(), attempted = Guid.CreateVersion7(), exclusive = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync($"""
                INSERT operations.LineDeliveries (Id, NotificationId, GroupId, Recipient, Text, CreatedAt, FirstAttemptAt)
                VALUES ({pending},{first},{Guid.CreateVersion7()},'pending',{original},{now},NULL),
                       ({attempted},{first},{Guid.CreateVersion7()},'attempted',{original},{now},{now}),
                       ({exclusive},{first},{Guid.CreateVersion7()},'exclusive',{"Alert\ntarget"},{now},{now});
                """, token);
            PingTransitionDelivery ping = new(new(device, "192.0.2.1", 1, now, Reachability.Unknown, Reachability.Unreachable, new("Test", [])), 0);
            EventTimelineDelivery entry = new(Guid.CreateVersion7(), new("inventory", now, device, "device", "Change", "details", "/devices"));
            await Deliver(PingTransitionDelivery.Kind, ping);
            await Deliver(EventTimelineWork.Kind, entry);
            AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, Guid.CreateVersion7(),
                AgentLogSourceKind.Journal, "test", 1, [new(Guid.CreateVersion7(), now, "line", null, null, null, null, null)]);
            logs.HostLogs.Add(new HostLog(agent, batch, 0, now));
            logs.HostLogSecurityReferences.Add(new() { AgentId = agent, MessageId = batch.Items[0].MessageId, DeliveryId = Guid.CreateVersion7() });
            await logs.SaveChangesAsync(token);

            DeviceDeleted deletion = new(device,[agent]);
            await Deliver(nameof(DeviceDeleted), deletion);
            await Deliver(nameof(DeviceDeleted), deletion);
            await Deliver(PingTransitionDelivery.Kind, ping);
            await Deliver(NotificationWork.Kind, notice);
            await Deliver(EventTimelineWork.Kind, entry);
            HostLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logOptions),
                new EventOutbox(new OutboxWriter([])), timeline);
            Assert.AreEqual(LogReceiptStatus.Invalid, (await ingestion.ReceiveAsync(new(agent,device,1,batch), token)).Status);
            Assert.IsFalse(await logs.HostLogs.AnyAsync(token));
            Assert.IsFalse(await logs.HostLogSecurityReferences.AnyAsync(token));
            Assert.AreEqual(0, await db.Database.SqlQuery<int>($"""
                SELECT (SELECT COUNT(*) FROM operations.PingAlerts)+(SELECT COUNT(*) FROM operations.PingTransitionCursors)
                       +(SELECT COUNT(*) FROM operations.TimelineRecords) AS [Value]
                """).SingleAsync(token));
            Assert.AreEqual(second, await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM operations.Notifications").SingleAsync(token));
            Assert.AreEqual("Alert\nsibling", await db.Database.SqlQuery<string>($"SELECT Text AS [Value] FROM operations.LineDeliveries WHERE Id={pending} AND NotificationId={second}").SingleAsync(token));
            Assert.AreEqual(original, await db.Database.SqlQuery<string>($"SELECT Text AS [Value] FROM operations.LineDeliveries WHERE Id={attempted}").SingleAsync(token));
            Assert.IsFalse(await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM operations.LineDeliveries WHERE Id={exclusive}").AnyAsync(token));
            await Deliver(nameof(DeviceDeleted), new DeviceDeleted(sibling,[]));
            Assert.IsFalse(await db.Database.SqlQuery<Guid>($"SELECT Id AS [Value] FROM operations.LineDeliveries").AnyAsync(token));
        }, context.CancellationToken);
}
