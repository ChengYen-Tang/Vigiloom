using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Scheduling;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class SchedulingReadSqlTests(TestContext testContext)
{
    [TestMethod]
    public Task AuditFeed_ReturnsOnlyApprovedActionsReferencesAndOutcomes() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        ServiceCollection services = new();
        services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
        await using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<SchedulingDbContext> contexts = provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>();
        await using (SchedulingDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
        DashboardAuditStore writer = new(contexts);
        Guid actor = Guid.CreateVersion7();
        long[] ids = await writer.BeginAsync(actor, "/recurring/trigger", ["vigiloom-speed-test", "vigiloom-sigma-refresh", "secret-unapproved-reference"], token);
        await writer.CompleteAsync(ids, "accepted", token);
        await writer.BeginAsync(actor, "secret-unapproved-action", ["1"], token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SchedulingAuditPage page = await new SchedulingAuditFeed(contexts).QueryAsync(now.AddDays(-1), now.AddDays(1), 1, token);
        Assert.HasCount(4, page.Items);
        SchedulingAuditEntry[] recurring = page.Items.Where(item => item.Action == SchedulingAuditAction.RecurringTrigger).ToArray();
        Assert.HasCount(3, recurring);
        Assert.IsTrue(recurring.All(item => item.Outcome == SchedulingAuditOutcome.Accepted));
        Assert.AreEqual(1, recurring.Count(item => item.Reference == "vigiloom-speed-test"));
        Assert.AreEqual(1, recurring.Count(item => item.Reference == "vigiloom-sigma-refresh"));
        Assert.AreEqual(1, recurring.Count(item => item.Reference is null));
        Assert.AreEqual(1, page.Items.Count(item => item.Action == SchedulingAuditAction.Unknown && item.Reference is null));
    }, testContext.CancellationToken);

}
