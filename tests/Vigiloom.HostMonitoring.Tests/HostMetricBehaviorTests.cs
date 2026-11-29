using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostMetricBehaviorTests(TestContext context)
{
    [TestMethod]
    public Task MetricSettingsInheritAndOverridePlatformValues() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            var options = Options(database.ConnectionString);
            var settings = new HostMetricConfiguration(new PooledDbContextFactory<HostMonitoringDbContext>(options), TimeProvider.System);
            var device = Guid.CreateVersion7();
            var actor = Guid.CreateVersion7();
            var platform = await settings.GetAsync(null, token);
            var updated = await settings.UpdateAsync(null, new(new(45, 90), platform.Version), actor, token);
            Assert.IsNotNull(updated);
            var inherited = await settings.GetAsync(device, token);
            Assert.AreEqual(updated.Effective, inherited.Effective);
            var custom = await settings.UpdateAsync(device, new(new(null, 120), inherited.Version), actor, token);
            Assert.IsNotNull(custom);
            Assert.AreEqual(new AgentMetricSettings(45, 120), custom.Effective.Settings);
            Assert.IsNull(await settings.UpdateAsync(device, new(new(null, 180), inherited.Version), actor, token));
            var cleared = await settings.UpdateAsync(device, new(new(null, null), custom.Version), actor, token);
            Assert.IsNotNull(cleared);
            Assert.AreEqual(updated.Effective.Settings, cleared.Effective.Settings);
        }, context.CancellationToken);

    [TestMethod]
    public Task MetricHistoryCombinesRollupsAndRawByAgentAndSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            var options = Options(database.ConnectionString);
            var factory = new PooledDbContextFactory<HostMonitoringDbContext>(options);
            var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            var device = Guid.CreateVersion7();
            var agent = Guid.CreateVersion7();
            var batch = Guid.CreateVersion7();
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                db.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = device, DeviceGeneration = 1 });
                void Add(int ordinal, int minute, string source, double value) => db.HostMetrics.Add(new HostMetric(agent, batch, ordinal,
                    new(Guid.CreateVersion7(), start.AddMinutes(minute), AgentMetricKind.CpuCorePercent, source, null, value), start));
                Add(0, 1, "cpu", 10); Add(1, 2, "cpu", 20); Add(2, 6, "cpu", 30); Add(3, 6, "CPU", 99);
                await db.SaveChangesAsync(token);
            }
            await new HostMetricMaintenance(factory, NullLogger<HostMetricMaintenance>.Instance).RollupAsync(token);
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                db.HostMetrics.Add(new HostMetric(agent, batch, 4,
                    new(Guid.CreateVersion7(), start.AddMinutes(7), AgentMetricKind.CpuCorePercent, "cpu", null, 50), start));
                await db.SaveChangesAsync(token);
            }
            var result = await new HostMetricReader(factory).AggregateAsync(device, agent, start, start.AddMinutes(10),
                AgentMetricKind.CpuCorePercent, "cpu", null, 300, token);
            Assert.IsNotNull(result);
            Assert.HasCount(2, result.Buckets);
            Assert.AreEqual(15d, result.Buckets[0].Average);
            Assert.AreEqual(40d, result.Buckets[1].Average);
            Assert.AreEqual(2L, result.Buckets[1].Samples);
        }, context.CancellationToken);

    private static DbContextOptions<HostMonitoringDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
}
