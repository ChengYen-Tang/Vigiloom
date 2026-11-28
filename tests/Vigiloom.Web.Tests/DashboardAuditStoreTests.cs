using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Scheduling;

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
            var options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(options)) await db.Database.MigrateAsync(token);
            var store = new DashboardAuditStore(new PooledDbContextFactory<SchedulingDbContext>(options));
            var ids = await store.BeginAsync(Guid.CreateVersion7(), "/recurring/trigger", ["one", "two"], token);
            Assert.HasCount(2, ids);
            await store.CompleteAsync(ids, "accepted", token);
            await using var verify = new SchedulingDbContext(options);
            var count = await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [scheduling].[DashboardAudit] WHERE [Result] = 'accepted'").SingleAsync(token);
            Assert.AreEqual(2, count);
            var feed = new SchedulingAuditFeed(new PooledDbContextFactory<SchedulingDbContext>(options));
            var now = DateTimeOffset.UtcNow;
            var page = await feed.QueryAsync(now.AddMinutes(-5), now.AddMinutes(5), 1, token);
            Assert.HasCount(2, page.Items);
            Assert.IsTrue(page.Items.All(x => x.Action == SchedulingAuditAction.RecurringTrigger && x.Outcome == SchedulingAuditOutcome.Accepted));
        }, context.CancellationToken);
}
