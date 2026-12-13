using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogDefaultsTests(TestContext context)
{
    [TestMethod]
    public Task UpgradeProvisionsOnceAndPreservesAdministratorChoices() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            HostHeartbeat heartbeat = new(factory, TimeProvider.System);
            HostMonitoringLogConfiguration settings = new(factory, TimeProvider.System);
            RegisteredAgentIdentity linux = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RegisteredAgentIdentity windows = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid admin = Guid.CreateVersion7();
            Guid epoch = Guid.CreateVersion7();
            AgentCapabilities capabilities = new(AgentFeatures.All, AgentFeatures.None);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.BeginSessionAsync(linux, new(null, epoch), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(linux,
                new(1, epoch, 1, null, Runtime: new("old", "linux-x64")), token));
            Assert.IsEmpty((await settings.GetForAgentAsync(linux, token)).Sources);
            AgentHeartbeatReport upgraded = new(1, epoch, 2, null, Runtime: new("new", "linux-x64", Capabilities: capabilities));
            await Task.WhenAll(heartbeat.RecordAsync(linux, upgraded, token), heartbeat.RecordAsync(linux, upgraded, token));
            HostLogSourceView journal = (await settings.ListAsync(linux.DeviceId, token))!.Single();
            Assert.AreEqual(AgentLogSourceKind.Journal, journal.Settings.Kind);
            Assert.IsTrue(journal.Settings.Enabled);
            Assert.AreEqual(HostLogConfigurationStatus.Success, (await settings.RetireAsync(linux.DeviceId,
                journal.Settings.SourceId, journal.Version, admin, token)).Status);
            Guid next = Guid.CreateVersion7();
            await heartbeat.BeginSessionAsync(linux, new(epoch, next), token);
            await heartbeat.RecordAsync(linux, upgraded with { Epoch = next }, token);
            Assert.IsEmpty((await settings.GetForAgentAsync(linux, token)).Sources);

            await settings.CreateAsync(windows.DeviceId, new(AgentLogSourceKind.WindowsEvent, "Custom", "system", false, null), admin, token);
            await heartbeat.BeginSessionAsync(windows, new(null, epoch), token);
            await heartbeat.RecordAsync(windows, new(1, epoch, 1, null, Runtime: new("new", "win-x64", Capabilities: capabilities)), token);
            AgentLogSettingsSnapshot snapshot = await settings.GetForAgentAsync(windows, token);
            Assert.HasCount(3, snapshot.Sources);
            Assert.IsFalse(snapshot.Sources.Single(x => x.Name == "Custom").Enabled);
            Assert.IsTrue(snapshot.Sources.Single(x => x.Target == "Application").Enabled);
            Assert.IsTrue(snapshot.Sources.Single(x => x.Target == "Microsoft-Windows-Sysmon/Operational").Enabled);
            Assert.AreEqual(3, await db.Set<HostLogSourceAudit>().CountAsync(x => x.ActorId == windows.AgentId || x.ActorId == linux.AgentId, token));
        }, context.CancellationToken);
}
