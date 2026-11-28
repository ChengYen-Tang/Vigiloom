using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Operations.ApplicationLogs;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApplicationLogStorageTests(TestContext context)
{
    [TestMethod]
    public Task HistoryPagesWithinServiceAndValidatesQuery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = Options(database.ConnectionString);
            var service = Guid.CreateVersion7();
            var other = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            await using (var db = new CentralLogsDbContext(options))
            {
                await db.Database.MigrateAsync(token);
                var shared = Context(service);
                var otherContext = Context(other);
                db.LogRecords.AddRange(Enumerable.Range(0, 27).Select(i => Record(service, shared, now, [(byte)i])));
                db.LogRecords.Add(Record(other, otherContext, now, [100]));
                await db.SaveChangesAsync(token);
            }
            var history = new ApplicationLogHistory(new PooledDbContextFactory<CentralLogsDbContext>(options));
            var first = await history.GetAsync(service, now.AddMinutes(-1), now.AddMinutes(1), 1, null, token);
            var second = await history.GetAsync(service, now.AddMinutes(-1), now.AddMinutes(1), 2, null, token);
            Assert.HasCount(25, first.Items);
            Assert.IsTrue(first.HasMore);
            Assert.HasCount(2, second.Items);
            Assert.IsFalse(second.HasMore);
            Assert.HasCount(27, first.Items.Concat(second.Items).Select(x => x.Record[0]).Distinct());
            Assert.IsEmpty((await history.GetAsync(service, now.AddMinutes(-1), now.AddMinutes(1), 1, new string('1', 32), token)).Items);
            Assert.IsEmpty((await history.GetAsync(service, now.AddMinutes(1), now.AddMinutes(2), 1, null, token)).Items);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => history.GetAsync(service, now.AddMinutes(-1), now.AddMinutes(1), 1, new string('0', 32), token));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => history.GetAsync(service, now.AddDays(-32), now, 1, null, token));
        }, context.CancellationToken);

    [TestMethod]
    public Task CleanupPreservesRecentLogsAndSharedContexts() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = Options(database.ConnectionString);
            var service = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            await using (var db = new CentralLogsDbContext(options))
            {
                await db.Database.MigrateAsync(token);
                var shared = Context(service);
                var expired = Context(service);
                db.LogRecords.AddRange(Enumerable.Range(0, 501).Select(_ => Record(service, shared, now.AddDays(-15), [1])));
                db.LogRecords.AddRange(Record(service, shared, now.AddDays(-1), [2]), Record(service, expired, now.AddDays(-15), [3]));
                await db.SaveChangesAsync(token);
            }
            var cleanup = new ApplicationLogCleanup(new PooledDbContextFactory<CentralLogsDbContext>(options));
            var result = await cleanup.RunAsync(14, token);
            Assert.AreEqual(500, result.Logs);
            Assert.IsTrue(result.HasMore);
            var remaining = await cleanup.RunAsync(14, token);
            Assert.AreEqual(2, remaining.Logs);
            Assert.AreEqual(1, remaining.Contexts);
            Assert.IsFalse(remaining.HasMore);
            Assert.AreEqual(0, (await cleanup.RunAsync(14, token)).Logs);
            await using var check = new CentralLogsDbContext(options);
            Assert.AreEqual(1, await check.LogRecords.CountAsync(token));
            Assert.AreEqual(1, await check.LogContexts.CountAsync(token));
            CollectionAssert.AreEqual(new byte[] { 2 }, (await check.LogRecords.SingleAsync(token)).RecordPayload);
        }, context.CancellationToken);

    [TestMethod]
    public Task StoragePreservesTraceAndRestrictsContextToItsService() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = Options(database.ConnectionString);
            var service = Guid.CreateVersion7();
            var other = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var trace = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            var span = Enumerable.Range(16, 8).Select(i => (byte)i).ToArray();
            long contextId;
            await using (var db = new CentralLogsDbContext(options))
            {
                await db.Database.MigrateAsync(token);
                var logContext = Context(service);
                var record = Record(service, logContext, now, [3]);
                record.TraceId = trace;
                record.SpanId = span;
                db.LogRecords.Add(record);
                await db.SaveChangesAsync(token);
                contextId = logContext.RowId;
            }
            await using (var db = new CentralLogsDbContext(options))
            {
                var saved = await db.LogRecords.SingleAsync(token);
                CollectionAssert.AreEqual(trace, saved.TraceId);
                CollectionAssert.AreEqual(span, saved.SpanId);
                db.LogRecords.Add(new LogRecord { ServiceId = other, ContextId = contextId,
                    OccurredAt = now, ReceivedAt = now, RecordPayload = [4] });
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            await using (var db = new CentralLogsDbContext(options))
            {
                db.LogContexts.Remove(await db.LogContexts.SingleAsync(token));
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
        }, context.CancellationToken);

    private static DbContextOptions<CentralLogsDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;

    private static LogContext Context(Guid service) => new()
    {
        ServiceId = service, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = ""
    };

    private static LogRecord Record(Guid service, LogContext context, DateTimeOffset at, byte[] payload) => new()
    {
        ServiceId = service, Context = context, OccurredAt = at, ReceivedAt = at, RecordPayload = payload
    };
}
