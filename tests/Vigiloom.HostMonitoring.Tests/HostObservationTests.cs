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
            var options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            var factory = new PooledDbContextFactory<HostMonitoringDbContext>(options);
            var audit = new TemporalAuditWriter(new OutboxWriter([new TestOutboxHandler()]), new ConfigurationBuilder().Build());
            var settings = new HostInboxSettings(factory, audit, new EphemeralDataProtectionProvider());
            var actor = Guid.CreateVersion7();
            var before = await settings.GetAsync(token);
            Assert.IsTrue(before.CleanupReady);
            var preview = await settings.PreviewAsync(43200, before.RetentionDays, before.Version, actor, token);
            Assert.IsNotNull(preview);
            Assert.IsTrue(await settings.UpdateAsync(43200, before.RetentionDays, before.Version, preview.ConfirmationToken, actor, token));
            var after = await settings.GetAsync(token);
            Assert.AreEqual(43200, after.ReplaySeconds);
            await using var db = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
            await Assert.ThrowsAsync<SqlException>(() => settings.UpdateAsync(86400, after.RetentionDays, after.Version, null, actor, token));
            Assert.AreEqual(after.ReplaySeconds, (await settings.GetAsync(token)).ReplaySeconds);
        }, context.CancellationToken);

    [TestMethod]
    public Task HostRetentionChangesPersistWithAuditDelivery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            var options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            var factory = new PooledDbContextFactory<HostMonitoringDbContext>(options);
            var audit = new TemporalAuditWriter(new OutboxWriter([new TestOutboxHandler()]), new ConfigurationBuilder().Build());
            var settings = new HostOwnedMetricRetentionSettings(factory, audit, new EphemeralDataProtectionProvider());
            var actor = Guid.CreateVersion7();
            var initial = await settings.GetAsync(token);
            var preview = await settings.PreviewAsync(new(10, 60, initial.Version), actor, token);
            Assert.IsNotNull(preview);
            var saved = await settings.UpdateAsync(new(10, 60, initial.Version, preview.ConfirmationToken), actor, token);
            Assert.IsNotNull(saved);
            Assert.AreEqual(10, saved.RawDays);
            await using var db = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
            await Assert.ThrowsAsync<SqlException>(() => settings.UpdateAsync(new(20, 90, saved.Version, null), actor, token));
            Assert.AreEqual(saved, await settings.GetAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task RecordsHeartbeatSessionsInHostDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            var options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            var factory = new PooledDbContextFactory<HostMonitoringDbContext>(options);
            var heartbeat = new HostHeartbeat(factory, TimeProvider.System);
            var identity = new RegisteredAgentIdentity(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            var epoch = Guid.CreateVersion7();
            Assert.IsNull((await heartbeat.GetSessionAsync(identity, token))!.Epoch);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.BeginSessionAsync(identity, new(null, epoch), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.BeginSessionAsync(identity, new(null, epoch), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 2, null), token));
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 1, null), token));
            Assert.AreEqual(AgentIdentityStatus.Conflict, await heartbeat.BeginSessionAsync(identity, new(null, Guid.CreateVersion7()), token));
            await using var db = await factory.CreateDbContextAsync(token);
            var saved = await db.AgentStatuses.SingleAsync(token);
            Assert.AreEqual(identity.DeviceId, saved.DeviceId);
            Assert.AreEqual(epoch, saved.QueueReportEpoch);
            Assert.AreEqual(2L, saved.QueueReportSequence);
            Assert.IsNotNull(saved.LastHeartbeatAt);
            var monitor = new HostAgentMonitoring(factory, TimeProvider.System);
            var device = new DeviceAgentState(identity.DeviceId, identity.DeviceGeneration, true);
            var registration = new AgentRegistrationSummary(identity.AgentId, identity.DeviceGeneration, DateTimeOffset.UtcNow, null);
            var status = await monitor.GetAsync(device, registration, token);
            Assert.AreEqual(AgentConnectionState.Online, status.State);
            Assert.IsNotNull(status.LastHeartbeatAt);
            Assert.AreEqual(AgentConnectionState.NotRegistered, (await monitor.GetAsync(device, null, token)).State);
            Assert.AreEqual(AgentConnectionState.Disabled, (await monitor.GetAsync(device with { Eligible = false }, registration, token)).State);
            var settings = new HostAgentConfiguration(factory, heartbeat, TimeProvider.System);
            var actor = Guid.CreateVersion7();
            var platform = await settings.UpdateAsync(null, new AgentSettingsUpdate(new AgentSettingsOverrides(120, null, null), ""), actor, token);
            Assert.IsNotNull(platform);
            var deviceSettings = await settings.UpdateAsync(identity.DeviceId, new AgentSettingsUpdate(new AgentSettingsOverrides(90, null, null), ""), actor, token);
            Assert.IsNotNull(deviceSettings);
            Assert.AreEqual(90, (await settings.GetForAgentAsync(identity, token))!.Settings.HeartbeatSeconds);
            Assert.IsNull(await settings.UpdateAsync(null, new AgentSettingsUpdate(new AgentSettingsOverrides(60, null, null), ""), actor, token));
            Assert.AreEqual(2, await db.Set<AgentSettingAudit>().CountAsync(token));
            Assert.AreEqual(AgentSettingsApplyState.WaitingForReport, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            var targetSettings = (await settings.GetForAgentAsync(identity, token))!;
            var report = new AgentConfigurationReport(targetSettings, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 3, null, report), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            var changed = await settings.UpdateAsync(identity.DeviceId, new AgentSettingsUpdate(new AgentSettingsOverrides(75, null, null), deviceSettings.Version), actor, token);
            Assert.IsNotNull(changed);
            Assert.AreEqual(AgentSettingsApplyState.Pending, (await monitor.GetSettingsStatusAsync(device, registration, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.NotRegistered, (await monitor.GetSettingsStatusAsync(device, null, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.WaitingForReport, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            var capacity = AgentQueueCapacitySnapshot.Create(AgentQueueCapacity.Default);
            var queue = new AgentQueueSnapshot(0, 0, 0, capacity.Capacity.PayloadBytes, capacity.Capacity.BatchCount);
            var capacityReport = new AgentQueueCapacityReport(capacity, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 4, queue, CapacityConfiguration: capacityReport), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            var queueSettings = new HostQueueCapacity(factory, TimeProvider.System);
            var queueUpdate = new AgentQueueCapacityUpdate(new AgentQueueCapacityOverrides(128L * 1024 * 1024, null), "");
            Assert.IsNotNull(await queueSettings.UpdateAsync(identity.DeviceId, queueUpdate, actor, token));
            Assert.AreEqual(AgentSettingsApplyState.Pending, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            var newCapacity = await queueSettings.GetForAgentAsync(identity, token);
            Assert.AreEqual(128L * 1024 * 1024, newCapacity.Capacity.PayloadBytes);
            var newQueue = new AgentQueueSnapshot(0, 0, 0, newCapacity.Capacity.PayloadBytes, newCapacity.Capacity.BatchCount);
            var newReport = new AgentQueueCapacityReport(newCapacity, DateTimeOffset.UtcNow, null);
            Assert.AreEqual(AgentIdentityStatus.Success, await heartbeat.RecordAsync(identity, new AgentHeartbeatReport(1, epoch, 5, newQueue, CapacityConfiguration: newReport), token));
            Assert.AreEqual(AgentSettingsApplyState.Applied, (await monitor.GetQueueCapacityStatusAsync(device, registration, token)).State);
            Assert.AreEqual(1, await db.Set<AgentQueueCapacityAudit>().CountAsync(token));
            Assert.AreEqual(AgentSettingsApplyState.NotRegistered, (await monitor.GetQueueCapacityStatusAsync(device, null, token)).State);
            Assert.AreEqual(AgentSettingsApplyState.Disabled, (await monitor.GetQueueCapacityStatusAsync(device with { Eligible = false }, registration, token)).State);
            var targetUpdate = new RecordedAgentUpdateTarget(Guid.CreateVersion7(), identity.AgentId, Guid.CreateVersion7(), "1.2.3", "win-x64", new string('a', 64), DateTimeOffset.UtcNow);
            var updateResults = new HostUpdateResults(factory, new TargetReader(targetUpdate), TimeProvider.System);
            var updateReport = new AgentUpdateResult(Guid.CreateVersion7(), targetUpdate.UpdateId, targetUpdate.PackageId, targetUpdate.ManifestSha256, 1,
                AgentUpdateResultKind.Succeeded, DateTimeOffset.UtcNow, false, null);
            Assert.AreEqual(AgentUpdateResultStatus.Success, await updateResults.ReceiveAsync(identity, updateReport, token));
            Assert.AreEqual(AgentUpdateResultStatus.Success, await updateResults.ReceiveAsync(identity, updateReport, token));
            Assert.AreEqual(AgentUpdateResultStatus.Conflict, await updateResults.ReceiveAsync(identity, updateReport with { Sequence = 2 }, token));
            Assert.AreEqual("1.2.3", (await updateResults.GetAsync(identity.AgentId, token))!.LatestResult!.PackageVersion);
            var newIdentity = new RegisteredAgentIdentity(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            var newTarget = targetUpdate with { AgentId = newIdentity.AgentId, UpdateId = Guid.CreateVersion7() };
            var newResults = new HostUpdateResults(factory, new TargetReader(newTarget), TimeProvider.System);
            var newUpdateReport = updateReport with { MessageId = Guid.CreateVersion7(), UpdateId = newTarget.UpdateId };
            Assert.AreEqual(AgentUpdateResultStatus.Success, await newResults.ReceiveAsync(newIdentity, newUpdateReport, token));
            Assert.AreEqual("1.2.3", (await newResults.GetAsync(newIdentity.AgentId, token))!.LatestResult!.PackageVersion);
        }, context.CancellationToken);

    [TestMethod]
    public Task InitializesFreshInboxPolicyOnce() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            await HostTestDatabase.InitializeAsync(target.ConnectionString, token);
            var options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            await using var db = new HostMonitoringDbContext(options);
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            var policy = await db.ReplayPolicies.SingleAsync(token);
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
        public string MessageType => TemporalOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
