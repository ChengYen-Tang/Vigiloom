using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Scheduling;
using Vigiloom.Web.Diagnostics;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DashboardAuditStoreTests(TestContext context)
{
    [TestMethod]
    public Task RecordsDashboardMutationsAndOutcomes() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            DashboardAuditStore store = new(new PooledDbContextFactory<SchedulingDbContext>(options));
            long[] ids = await store.BeginAsync(Guid.CreateVersion7(), "/recurring/trigger", ["one", "two"], token);
            Assert.HasCount(2, ids);
            await store.CompleteAsync(ids, "accepted", token);
            await using SchedulingDbContext verify = new(options);
            int count = await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [scheduling].[DashboardAudit] WHERE [Result] = 'accepted'").SingleAsync(token);
            Assert.AreEqual(2, count);
            SchedulingAuditFeed feed = new(new PooledDbContextFactory<SchedulingDbContext>(options));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SchedulingAuditPage page = await feed.QueryAsync(now.AddMinutes(-5), now.AddMinutes(5), 1, token);
            Assert.HasCount(2, page.Items);
            Assert.IsTrue(page.Items.All(x => x.Action == SchedulingAuditAction.RecurringTrigger && x.Outcome == SchedulingAuditOutcome.Accepted));
        }, context.CancellationToken);
    [TestMethod]
    public Task RetentionDeletesCompletedRecordsAndPreservesStartedWork() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<SchedulingDbContext> factory = new(options);
            DashboardAuditStore store = new(factory);
            long[] ids = await store.BeginAsync(Guid.CreateVersion7(), "/recurring/trigger", ["one", "two", "three"], token);
            await store.CompleteAsync(ids[..2], "accepted", token);
            DashboardAuditRetention retention = new(factory);
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.AreEqual(2L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(1, await retention.DeleteAsync(cutoff, 1, token));
            Assert.AreEqual(1L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(1, await retention.DeleteAsync(cutoff, 500, token));
            Assert.AreEqual(0L, await retention.CountAsync(cutoff, token));
            await using SchedulingDbContext verify = new(options);
            Assert.AreEqual(1, await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [scheduling].[DashboardAudit] WHERE [Result] = 'started'").SingleAsync(token));
        }, context.CancellationToken);
}
