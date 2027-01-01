using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.HostMonitoring.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Application.AgentPackages;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostObservationMigrationTests(TestContext context)
{
    [TestMethod]
    public Task HostInboxPolicyUsesHostDataAndTransactionalAudit() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            EventAuditWriter audit = new(new OutboxWriter([new TestOutboxHandler()]));
            HostInboxSettings settings = new(factory, audit, new EphemeralDataProtectionProvider());
            Guid actor = Guid.CreateVersion7();
            AgentInboxSettingsSnapshot before = await settings.GetAsync(token);
            Assert.IsTrue(before.CleanupReady);
            AgentInboxSettingsPreview? preview = await settings.PreviewAsync(43200, before.RetentionDays, before.Version, actor, token);
            Assert.IsNotNull(preview);
            Assert.IsTrue(await settings.UpdateAsync(43200, before.RetentionDays, before.Version, preview.ConfirmationToken, actor, token));
            AgentInboxSettingsSnapshot after = await settings.GetAsync(token);
            Assert.AreEqual(43200, after.ReplaySeconds);
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
            await Assert.ThrowsAsync<SqlException>(() => settings.UpdateAsync(86400, after.RetentionDays, after.Version, null, actor, token));
            Assert.AreEqual(after.ReplaySeconds, (await settings.GetAsync(token)).ReplaySeconds);
        }, context.CancellationToken);

    [TestMethod]
    public Task RecordsHeartbeatSessionsInHostDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            HostHeartbeat? heartbeat = new(factory, TimeProvider.System);
            RegisteredAgentIdentity? identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid epoch = Guid.CreateVersion7();
            Assert.IsNull((await heartbeat.GetSessionAsync(identity, token))!.Epoch);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.BeginSessionAsync(identity, new(null, epoch), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.BeginSessionAsync(identity, new(null, epoch), token));
            AgentCapabilities capabilities = new(AgentFeatures.All, AgentFeatures.Metrics | AgentFeatures.Yara);
            AgentRuntimeReport runtime = new("0.1.0", "win-x64-compat", ModuleFailures: [new(AgentModule.Inventory, DateTimeOffset.UtcNow)],
                Capabilities: capabilities, CpuFeatures: AgentCpuFeatures.Sse3);
            AgentLogStatusReport logs = new(new string('a', 64), false, []);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 2, null, Runtime: runtime, LogStatus: logs), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 1, null), token));
            Assert.AreEqual(AgentIdentityStatus.Conflict, await heartbeat.BeginSessionAsync(identity, new(null, Guid.CreateVersion7()), token));
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            HostAgentStatus saved = await db.AgentStatuses.SingleAsync(token);
            Assert.AreEqual(identity.DeviceId, saved.DeviceId);
            Assert.AreEqual(epoch, saved.QueueReportEpoch);
            Assert.AreEqual(2L, saved.QueueReportSequence);
            Assert.IsNotNull(saved.LastHeartbeatAt);
            HostAgentMonitoring monitor = new(factory, TimeProvider.System);
            DeviceAgentState device = new(identity.DeviceId, identity.DeviceGeneration, true);
            AgentRegistrationSummary registration = new(identity.AgentId, identity.DeviceGeneration, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(epoch, (await heartbeat.GetSessionAsync(identity, token))?.Epoch);
            Assert.IsNull(await heartbeat.GetSessionAsync(identity with { DeviceGeneration = 2 }, token));
            Assert.AreEqual(logs.Revision, (await monitor.GetLogStatusAsync(device, registration, token))?.Report.Revision);
            Assert.AreEqual(2L, (await monitor.GetSecurityObservationAsync(device, registration, token)).Agent?.QueueReportSequence);
            DeviceAgentState other = device with { DeviceId = Guid.CreateVersion7() };
            Assert.IsNull(await monitor.GetLogStatusAsync(other, registration, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.GetSecurityObservationAsync(other, registration, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.GetSettingsStatusAsync(other, registration, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.GetQueueCapacityStatusAsync(other, registration, token));
            AgentConnectionStatus status = await monitor.GetAsync(device, registration, token);
            AgentConnectionStatus summary = (await monitor.GetConnectionsAsync([new(device, registration)], token))[identity.DeviceId];
            Assert.IsNotNull(saved.FirstHeartbeatAt);
            Assert.AreEqual(new HeartbeatChanges(saved.FirstHeartbeatAt, null, null, null), summary.Changes);
            Assert.AreEqual(runtime.Version, summary.RuntimeVersion);
            AgentVersionObservation? observation = await new HostUpdateResults(factory, new TargetReader(
                new(Guid.CreateVersion7(), identity.AgentId, Guid.CreateVersion7(), "0.1.0", runtime.RuntimeIdentifier, new string('a', 64), DateTimeOffset.UtcNow)),
                TimeProvider.System).GetAsync(identity.AgentId, token);
            Assert.AreEqual(runtime.RuntimeIdentifier, observation?.ReportedRuntimeIdentifier);
            Assert.AreEqual(runtime.CpuFeatures, observation?.CpuFeatures);
            Assert.AreEqual(1, summary.FailedModuleCount);
            AgentConnectionStatus recent = Assert.ContainsSingle(await monitor.GetRecentAsync(ids =>
            {
                Assert.AreEqual(identity.DeviceId, Assert.ContainsSingle(ids));
                return Task.FromResult<DeviceAgentOverview[]>([new(device, registration)]);
            }, token));
            Assert.AreEqual(summary, recent);
            // Existing registrations have a last heartbeat but no transition history after migration.
            await db.AgentStatuses.Where(x => x.Id == identity.AgentId)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.FirstHeartbeatAt, (DateTimeOffset?)null), token);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, null, token));
            AgentConnectionStatus upgraded = (await monitor.GetConnectionsAsync([new(device, registration)], token))[identity.DeviceId];
            Assert.IsNull(upgraded.Changes);
            Assert.IsEmpty(await monitor.GetRecentAsync(_ => Task.FromResult<DeviceAgentOverview[]>(
                [new(device, registration with { Id = Guid.CreateVersion7() })]), token));
            Assert.AreEqual(AgentConnectionState.Online, status.State);
            Assert.AreEqual(capabilities, status.Process?.Capabilities);
            Assert.AreEqual(AgentModule.Inventory, status.Process?.ModuleFailures?.Single().Module);
            Assert.IsNotNull(status.LastHeartbeatAt);
            Assert.AreEqual(AgentConnectionState.NotRegistered, (await monitor.GetAsync(device, null, token)).State);
            Assert.AreEqual(AgentConnectionState.Disabled, (await monitor.GetAsync(device with { Eligible = false }, registration, token)).State);
            HostAgentConfiguration? settings = new(factory, heartbeat, TimeProvider.System);
            Guid actor = Guid.CreateVersion7();
            AgentSettingsOverrides defaults = new(120, null, null) { Features = new(AgentFeatures.None, AgentFeatures.Metrics | AgentFeatures.Logs) };
            AgentSettingsView? platform = await settings.UpdateAsync(null, new AgentSettingsUpdate(defaults, ""), actor, token);
            Assert.IsNotNull(platform);
            AgentSettingsOverrides overrides = new(90, null, null) { Features = new(AgentFeatures.Metrics, AgentFeatures.None) };
            AgentSettingsView? deviceSettings = await settings.UpdateAsync(identity.DeviceId, new AgentSettingsUpdate(overrides, ""), actor, token);
            Assert.IsNotNull(deviceSettings);
            Assert.AreEqual(90, (await settings.GetForAgentAsync(identity, token))!.Settings.HeartbeatSeconds);
            Assert.IsNull(await settings.UpdateAsync(null, new AgentSettingsUpdate(new AgentSettingsOverrides(60, null, null), ""), actor, token));
            Assert.AreEqual(2, await db.Set<AgentSettingAudit>().CountAsync(token));
            Assert.AreEqual(AgentSettingsApplyState.WaitingForReport, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            AgentSettingsSnapshot targetSettings = (await settings.GetForAgentAsync(identity, token))!;
            Assert.IsTrue(targetSettings.Settings.IsEnabled(AgentFeatures.Metrics));
            Assert.IsFalse(targetSettings.Settings.IsEnabled(AgentFeatures.Logs));
            AgentConfigurationReport report = new(targetSettings, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 3, null, report), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            Assert.AreEqual(targetSettings.Settings.Features, (await monitor.GetSettingsStatusAsync(device, registration, token)).Applied?.Settings.Features);
            AgentSettingsView? changed = await settings.UpdateAsync(identity.DeviceId, new AgentSettingsUpdate(new AgentSettingsOverrides(75, null, null), deviceSettings.Version), actor, token);
            Assert.IsNotNull(changed);
            Assert.AreEqual(AgentSettingsApplyState.Pending, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.NotRegistered, (await monitor.GetSettingsStatusAsync(device, null, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.WaitingForReport, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            AgentQueueCapacitySnapshot capacity = AgentQueueCapacitySnapshot.Create(AgentQueueCapacity.Default);
            AgentQueueSnapshot queue = new(0, 0, 0, capacity.Capacity.PayloadBytes, capacity.Capacity.BatchCount);
            AgentQueueCapacityReport capacityReport = new(capacity, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 4, queue, CapacityConfiguration: capacityReport), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            HostQueueCapacity queueSettings = new(factory, TimeProvider.System);
            AgentQueueCapacityUpdate queueUpdate = new(new AgentQueueCapacityOverrides(128L * 1024 * 1024, null), "");
            Assert.IsNotNull(await queueSettings.UpdateAsync(identity.DeviceId, queueUpdate, actor, token));
            Assert.AreEqual(AgentSettingsApplyState.Pending, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            AgentQueueCapacitySnapshot newCapacity = await queueSettings.GetForAgentAsync(identity, token);
            Assert.AreEqual(128L * 1024 * 1024, newCapacity.Capacity.PayloadBytes);
            AgentQueueSnapshot newQueue = new(0, 0, 0, newCapacity.Capacity.PayloadBytes, newCapacity.Capacity.BatchCount);
            AgentQueueCapacityReport newReport = new(newCapacity, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 5, newQueue, CapacityConfiguration: newReport), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            Assert.AreEqual(1, await db.Set<AgentQueueCapacityAudit>().CountAsync(token));
            Assert.AreEqual(AgentSettingsApplyState.NotRegistered, (await monitor.GetQueueCapacityStatusAsync(device, null, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.Disabled, (await monitor.GetQueueCapacityStatusAsync(device with { Eligible = false }, registration, token)).State);
            RecordedAgentUpdateTarget targetUpdate = new(Guid.CreateVersion7(), identity.AgentId, Guid.CreateVersion7(), "1.2.3", "win-x64", new string('a', 64), DateTimeOffset.UtcNow);
            HostUpdateResults? updateResults = new(factory, new TargetReader(targetUpdate), TimeProvider.System);
            AgentUpdateResult updateReport = new(Guid.CreateVersion7(), targetUpdate.UpdateId, targetUpdate.PackageId, targetUpdate.ManifestSha256, 1,
                AgentUpdateResultKind.Succeeded, DateTimeOffset.UtcNow, false, null);
            Assert.AreEqual(AgentUpdateResultStatus.Success, await updateResults.ReceiveAsync(identity, updateReport, token));
            Assert.AreEqual(AgentUpdateResultStatus.Success, await updateResults.ReceiveAsync(identity, updateReport, token));
            Assert.AreEqual(AgentUpdateResultStatus.Conflict, await updateResults.ReceiveAsync(identity, updateReport with { Sequence = 2 }, token));
            Assert.AreEqual("1.2.3", (await updateResults.GetAsync(identity.AgentId, token))!.LatestResult!.PackageVersion);
            FleetObservations fleet = await updateResults.ReadFleetAsync(new([identity.AgentId], [targetUpdate.UpdateId]), token);
            Assert.AreEqual(identity.AgentId, fleet.Runtimes.Single().AgentId);
            Assert.AreEqual(AgentUpdateResultKind.Succeeded, fleet.Receipts.Single().Result);
            RegisteredAgentIdentity? newIdentity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RecordedAgentUpdateTarget newTarget = targetUpdate with { AgentId = newIdentity.AgentId, UpdateId = Guid.CreateVersion7() };
            HostUpdateResults? newResults = new(factory, new TargetReader(newTarget), TimeProvider.System);
            AgentUpdateResult newUpdateReport = updateReport with { MessageId = Guid.CreateVersion7(), UpdateId = newTarget.UpdateId };
            Assert.AreEqual(AgentUpdateResultStatus.Success, await newResults.ReceiveAsync(newIdentity, newUpdateReport, token));
            Assert.AreEqual("1.2.3", (await newResults.GetAsync(newIdentity.AgentId, token))!.LatestResult!.PackageVersion);
        }, context.CancellationToken);

    [TestMethod]
    public Task RecentHostsContinuePastStaleBindingsWithIdenticalHeartbeatTimes() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(target.ConnectionString).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            DateTimeOffset time = DateTimeOffset.UtcNow;
            HostAgentStatus[] hosts = Enumerable.Range(0, 44)
                .Select(_ => new HostAgentStatus(Guid.CreateVersion7(), Guid.CreateVersion7(), 1, time)).ToArray();
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                foreach (HostAgentStatus host in hosts) host.RecordHeartbeat(time);
                db.AgentStatuses.AddRange(hosts);
                await db.SaveChangesAsync(token);
            }

            HostAgentStatus[] current = hosts.OrderByDescending(host => host.RowId).Skip(32).ToArray();
            HostAgentMonitoring monitor = new(factory, TimeProvider.System);
            IReadOnlyList<AgentConnectionStatus> recent = await monitor.GetRecentAsync(ids =>
                Task.FromResult(current.Where(host => ids.Contains(host.DeviceId)).Select(host =>
                    new DeviceAgentOverview(new(host.DeviceId, 1, true), new(host.Id, 1, time, null))).ToArray()), token);
            Assert.AreSequenceEqual(current.Take(10).Select(host => host.DeviceId), recent.Select(host => host.DeviceId));
        }, context.CancellationToken);

    [TestMethod]
    public Task InitializesFreshInboxPolicyOnce() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            await using HostMonitoringDbContext db = new(options);
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            AgentReplayPolicy policy = await db.ReplayPolicies.SingleAsync(token);
            Assert.IsTrue(policy.FreshInstallation);
            Assert.IsNotNull(policy.CleanupCutoverAt);
        }, context.CancellationToken);

    private sealed class TargetReader(RecordedAgentUpdateTarget target) : IRecordedAgentTargetReader
    {
        public Task<RecordedAgentUpdateTarget?> GetAsync(Guid agentId, Guid updateId, CancellationToken token) =>
            Task.FromResult<RecordedAgentUpdateTarget?>(target.AgentId == agentId && target.UpdateId == updateId ? target : null);
    }

    private sealed class TestOutboxHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
