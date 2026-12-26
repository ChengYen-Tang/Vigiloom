using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Network.Application;
using Vigiloom.Network.Application.PingHistory;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Application.SpeedTests;
using Vigiloom.Network.Persistence;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Domain;
using Vigiloom.Network.Tests.Fixtures;

namespace Vigiloom.Network.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PingSqlTests
{
    public TestContext TestContext { get; set; } = null!;
    [AssemblyCleanup] public static async Task Cleanup()
    {
        await ReusableNetworkDatabase.DisposeAsync();
        SqlTestDatabase.CompleteRun();
    }

    [TestMethod]
    public Task FollowAdapterAcrossAddressChangesAndRestoreManualTargets() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        Device device = new("desktop", "nat.example.org", true, clock.Now);
        RegisteredAgent agent = new() { Id = Guid.CreateVersion7(), DeviceId = device.Id, CreatedAt = clock.Now, Verifier = new byte[32] };
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            db.Devices.Add(device);
            db.Agents.Add(agent);
            await db.SaveChangesAsync(token);
        }
        DeviceManagement management = new(resources, clock);
        NetworkInventory inventory = new(resources, clock);
        Task Report(long generation, params string[] addresses) => inventory.ApplyAsync(
            new(device.Id, agent.Id, 0, generation), new(generation,
                [new("eth0", "LAN", "00:11:22:33:44:55", addresses), new("eth1", "WAN", null, ["192.0.2.1"])]), token);
        await Report(1, "192.0.2.20", "192.0.2.21", "127.0.0.1", "169.254.1.1", "2001:db8::1", "fe80::1%4");
        DeviceDetails original = (await management.GetAsync(device.Id, token))!;
        Assert.HasCount(2, original.Adapters);
        Assert.AreEqual(device.Address, original.Address);
        Guid actor = Guid.CreateVersion7();
        DeviceInput input = new(device.Name, device.Address, ["other.example.org"], true, Version: original.Version, Follow: new(["eth0"]));
        DeviceResult saved = await management.UpdateAsync(device.Id, input, actor, token);
        Assert.AreEqual(DeviceResultStatus.Success, saved.Status);
        Assert.AreEqual("192.0.2.20", saved.Device!.Address);
        Assert.AreEqual("192.0.2.21", Assert.ContainsSingle(saved.Device.AdditionalTargets));
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        DateTimeOffset start = PingRollupWriter.WindowStart(clock.Now);
        async Task MeasureAsync(string address, double latency)
        {
            await store.ReconcileAsync(policy, token);
            await DueAsync(network, token);
            PingLease lease = (await store.ClaimAsync(policy, token)).Single(item => item.Target == address);
            Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, address, latency), clock.Now, "central", token));
        }
        await MeasureAsync("192.0.2.20", 4);
        await Report(3, "192.0.2.30");
        await Report(2, "192.0.2.29");
        await MeasureAsync("192.0.2.30", 8);
        PingHistoryPage history = await new PingHistoryReader(network).QueryAsync(
            new(device.Id, start, start.AddMinutes(5), null, "central", AdapterId: "eth0"), token);
        Assert.AreEqual(2L, history.Total);
        Assert.AreEqual(6d, Assert.ContainsSingle(history.Buckets).AverageMilliseconds);
        Assert.AreSequenceEqual(new[] { "192.0.2.30", "192.0.2.20" }, history.Items.Select(row => row.Target));
        await Report(4, "2001:db8::1", "fe80::1");
        DeviceDetails waiting = (await management.GetAsync(device.Id, token))!;
        Assert.AreEqual("", waiting.Address);
        Assert.IsTrue(waiting.Enabled);
        await store.RefreshDeviceAsync(device.Id, Convert.FromBase64String(waiting.Version), policy, token);
        await using (NetworkDbContext db = network.CreateDbContext())
            Assert.IsFalse(await db.PingTargets.AnyAsync(row => row.Enabled && row.DeviceId == device.Id, token));
        DeviceResult ipv6 = await management.UpdateAsync(device.Id, input with { Version = waiting.Version, Follow = new(["eth0"], true) }, actor, token);
        Assert.AreEqual("2001:db8::1", ipv6.Device!.Address);
        DeviceResult manual = await management.UpdateAsync(device.Id, input with { Version = ipv6.Device.Version, Follow = new([]) }, actor, token);
        Assert.AreEqual(DeviceResultStatus.Success, manual.Status);
        await Report(5, "192.0.2.45");
        DeviceDetails restored = (await management.GetAsync(device.Id, token))!;
        Assert.AreEqual(device.Address, restored.Address);
        Assert.AreEqual("other.example.org", Assert.ContainsSingle(restored.AdditionalTargets));
    });

    [TestMethod]
    public Task StatusRetainsSettingsWithoutTargetsAndTargetsWithoutSettings() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        (Device device, _) = await SeedAsync(resources, token);
        Guid id = device.Id;
        byte[] version = device.Version;
        string address = device.Address;
        Task<DevicePingStatus> ReadAsync() => store.GetStatusAsync(id, [address], Convert.ToBase64String(version), token);

        DevicePingStatus empty = await ReadAsync();
        Assert.AreEqual(new PingPolicy(30, 2, 3, 2), empty.Policy);
        Assert.AreEqual(Reachability.Unknown, empty.Targets.Single().State);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingTargets.Add(new PingTargetState
            {
                DeviceId = id, DeviceVersion = version, Target = address, Enabled = true, DueAt = clock.Now,
                State = Reachability.Reachable, MeasuredAt = clock.Now, Outcome = PingOutcome.Success
            });
            await db.SaveChangesAsync(token);
        }
        DevicePingStatus current = await ReadAsync();
        Assert.AreEqual(empty.Policy, current.Policy);
        Assert.AreEqual(Reachability.Reachable, current.Targets.Single().State);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSettings.Add(new PingSetting { IntervalSeconds = 75, TimeoutSeconds = 4, FailureThreshold = 5, SuccessThreshold = 1 });
            await db.PingTargets.ExecuteUpdateAsync(update => update.SetProperty(t => t.Enabled, false), token);
            await db.SaveChangesAsync(token);
        }
        DevicePingStatus disabled = await ReadAsync();
        Assert.AreEqual(new PingPolicy(75, 4, 5, 1), disabled.Policy);
        Assert.AreEqual(Reachability.Unknown, disabled.Targets.Single().State);
        DevicePingStatus noTargets = await store.GetStatusAsync(id, [], Convert.ToBase64String(version), token);
        Assert.IsEmpty(noTargets.Targets);
        Assert.AreEqual(disabled.Policy, noTargets.Policy);
        IReadOnlyDictionary<Guid, DevicePingStatus> batch = await store.GetStatusesAsync([new(id, version, [address])], token);
        Assert.AreEqual(disabled.Policy, batch[id].Policy);
        Assert.AreEqual(disabled.Targets.Single(), batch[id].Targets.Single());
    });

    [TestMethod]
    public Task StatusQueriesSupportIndependentModelsInOneProcess() => WithReusableDatabase(async (resources, network, token) =>
    {
        await using NetworkDbContext setup = network.CreateDbContext();
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(setup.Database.GetConnectionString(), sql => sql.UseCompatibilityLevel(150))
            .EnableServiceProviderCaching(false).Options;
        Factory<NetworkDbContext> isolated = new(() => new NetworkDbContext(options));
        TestDevicePingSource source = new(resources);
        TestClock clock = new();
        PingStore first = new(network, source, clock);
        PingStore second = new(isolated, source, clock);
        Guid id = Guid.CreateVersion7();
        DevicePingStatus single = await first.GetStatusAsync(id, ["a"], "AQ==", token);
        IReadOnlyDictionary<Guid, DevicePingStatus> batch = await second.GetStatusesAsync([new(id, [1], ["a"])], token);
        Assert.AreEqual(single.Policy, batch[id].Policy);
        Assert.AreEqual(single.Targets.Single(), batch[id].Targets.Single());
    });

    [TestMethod]
    public Task StatusBatchKeepsDeviceAndExactTargetTogether() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        (Device router, Device server) = await SeedAsync(resources, token);
        Guid first = router.Id;
        Guid second = server.Id;
        byte[] version = [1, 2, 3, 4, 5, 6, 7, 8];
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            foreach (Guid id in new[] { first, second })
                db.PingTargets.Add(new PingTargetState
                {
                    DeviceId = id, DeviceVersion = version, Target = "same.example", Enabled = true, DueAt = clock.Now,
                    State = Reachability.Reachable, MeasuredAt = clock.Now, Outcome = PingOutcome.Success,
                    LatencyMilliseconds = id == first ? 10 : 50
                });
            await db.SaveChangesAsync(token);
        }
        IReadOnlyDictionary<Guid, DevicePingStatus> batch = await store.GetStatusesAsync(
            [new(first, version, ["SAME.example", "same.example", "missing"]), new(second, version, ["same.example"])], token);
        Assert.AreEqual(Reachability.Unknown, batch[first].Targets[0].State);
        Assert.AreEqual(10d, batch[first].Targets[1].LatencyMilliseconds);
        Assert.AreEqual(Reachability.Unknown, batch[first].Targets[2].State);
        Assert.AreEqual(50d, batch[second].Targets.Single().LatencyMilliseconds);
    });

    [TestMethod]
    public Task OverviewMatchesTargetPriorityVersionAndStalenessOfFullStatus() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device router, Device server) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(await settings.GetAsync(token), token);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            PingTargetState[] targets = await db.PingTargets.ToArrayAsync(token);
            foreach (PingTargetState target in targets)
            {
                target.State = Reachability.Unreachable;
                target.Outcome = PingOutcome.Timeout;
                target.MeasuredAt = target.Target == server.Address ? clock.Now.AddMinutes(-5) : clock.Now;
            }
            await db.SaveChangesAsync(token);
        }

        PingDeviceSnapshot[] devices = [new(server.Id, server.Version, [server.Address, "::1"]), new(router.Id, new byte[8], [router.Address])];
        IReadOnlyDictionary<Guid, PingOverviewStatus> result = await store.GetOverviewAsync(devices, token);
        IReadOnlyDictionary<Guid, PingOverviewStatus> baseline = PingOverviewStatus.FromStatuses(await store.GetStatusesAsync(devices, token));
        Assert.AreEqual(baseline[router.Id], result[router.Id]);
        Assert.AreEqual(baseline[server.Id], result[server.Id]);
        Assert.AreEqual(Reachability.Unknown, result[router.Id].State);
        Assert.AreEqual("::1", result[server.Id].Target);
    });

    [TestMethod]
    public Task VerifyClaimedBatch_PreservesPositionsWhenOneLeaseOrDeviceIsStale() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device router, Device server) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        TestDevicePingSource source = new(resources);
        PingStore store = new(network, source, clock);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        IReadOnlyList<PingLease> leases = await store.ClaimAsync(policy, token);
        PingLease routerLease = leases.Single(lease => lease.DeviceId == router.Id);
        PingLease primary = leases.Single(lease => lease.DeviceId == server.Id && lease.Target == server.Address);
        PingLease additional = leases.Single(lease => lease.DeviceId == server.Id && lease.Target == "::1");
        Assert.AreSequenceEqual(new[] { true, false, true },
            await store.GetCurrentAsync([additional, routerLease with { Generation = routerLease.Generation - 1 }, primary], token));

        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device changed = await db.Devices.SingleAsync(device => device.Id == server.Id, token);
            changed.Update(changed.Name, "127.0.0.3", changed.DeepMonitoring, true, clock.Now);
            await db.SaveChangesAsync(token);
        }
        Assert.AreSequenceEqual(new[] { false, true, false },
            await store.GetCurrentAsync([primary, routerLease, additional], token));
    });

    [TestMethod]
    public Task PingAlertsFollowConfirmedTargetTransitions() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        Guid groupId;
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Group group = new("Original group", clock.Now);
            groupId = group.Id;
            db.Groups.Add(group);
            db.DeviceGroups.Add(new DeviceGroup(group.Id, device.Id));
            await db.SaveChangesAsync(token);
        }
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock, [new PingAlertSink()]);
        await store.ReconcileAsync(policy, token);
        for (int round = 0; round < 4; round++)
        {
            await DueAsync(network, token);
            foreach (PingLease? lease in await store.ClaimAsync(policy, token))
                Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Timeout, lease.Target, null), clock.Now, "central", token));
        }
        await using NetworkDbContext networkDb = network.CreateDbContext();
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(networkDb.Database.GetConnectionString()).Options;
        await using OperationsDbContext operations = new(options);
        Assert.AreEqual(3, await operations.Set<PingAlert>().CountAsync(token));
        Assert.AreEqual(3, await operations.Set<PingAlertEvent>().CountAsync(token));
        Assert.AreEqual(3, await operations.Set<Notification>().CountAsync(token));
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Group group = await db.Groups.SingleAsync(x => x.Id == groupId, token);
            group.Update("Renamed group", null, clock.Now);
            await db.SaveChangesAsync(token);
        }
        PingAlert alert = await operations.Set<PingAlert>().AsNoTracking().SingleAsync(x => x.DeviceId == device.Id, token);
        PingAlertEvent original = await operations.Set<PingAlertEvent>().AsNoTracking().SingleAsync(x => x.AlertId == alert.Id && !x.IsRecovery, token);
        Assert.AreEqual(device.Name, original.DeviceName);
        Assert.Contains("Original group", original.GroupsJson);
        Notification notification = await operations.Set<Notification>().SingleAsync(x => x.MessageId == original.MessageId, token);
        Assert.AreEqual(device.Id, notification.ResourceId);
        Assert.Contains("Original group", notification.Detail);
        await DueAsync(network, token);
        foreach (PingLease? lease in await store.ClaimAsync(policy, token))
            Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.MonitorError, null, null), clock.Now, "central", token));
        Assert.AreEqual(3, await operations.Set<PingAlert>().CountAsync(x => x.RecoveredAt == null, token));
        for (int round = 0; round < 2; round++)
        {
            await DueAsync(network, token);
            foreach (PingLease? lease in await store.ClaimAsync(policy, token))
                Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, lease.Target, 1), clock.Now, "central", token));
        }
        Assert.AreEqual(3, await operations.Set<PingAlert>().CountAsync(x => x.RecoveredAt != null, token));
        Assert.AreEqual(3, await operations.Set<PingAlertEvent>().CountAsync(x => x.IsRecovery, token));
        Assert.AreEqual(6, await operations.Set<Notification>().CountAsync(token));
        PingAlertEvent recovery = await operations.Set<PingAlertEvent>().AsNoTracking().SingleAsync(x => x.AlertId == alert.Id && x.IsRecovery, token);
        Assert.Contains("Renamed group", recovery.GroupsJson);
        NotificationReader reader = new(new Factory<OperationsDbContext>(() => new OperationsDbContext(options)));
        AlertEpisodePage episodes = await reader.GetEpisodesAsync(new NotificationQuery(1, "ping"), token);
        Assert.HasCount(3, episodes.Items);
        AlertEpisode episode = episodes.Items.Single(x => x.Id == alert.Id);
        Assert.AreEqual(device.Id, episode.ResourceId);
        Assert.AreEqual(alert.Target, episode.Target);
        Assert.IsNotNull(episode.RecoveredAt);
        Assert.IsEmpty((await reader.GetEpisodesAsync(new NotificationQuery(1, "service-health"), token)).Items);
        for (int i = 0; i < 51; i++)
            operations.Set<PingAlert>().Add(new PingAlert { DeviceId = device.Id, Target = $"192.0.2.{i}",
                OpenedAt = clock.Now.AddMinutes(i + 1), RecoveredAt = clock.Now.AddMinutes(i + 2) });
        await operations.SaveChangesAsync(token);
        AlertEpisodePage firstPage = await reader.GetEpisodesAsync(new NotificationQuery(1, "ping"), token);
        AlertEpisodePage secondPage = await reader.GetEpisodesAsync(new NotificationQuery(2, "ping"), token);
        Assert.HasCount(50, firstPage.Items);
        Assert.IsTrue(firstPage.HasMore);
        Assert.HasCount(4, secondPage.Items);
        Assert.IsFalse(secondPage.HasMore);
        Assert.IsEmpty(firstPage.Items.Select(x => x.Id).Intersect(secondPage.Items.Select(x => x.Id)));
    });

    [TestMethod]
    public Task PingAlertFailureRollsBackTransitionAndSample() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        TestDevicePingSource source = new(resources);
        PingStore store = new(network, source, clock, [new PingAlertSink(), new FailingTransitionSink()]);
        await store.ReconcileAsync(policy, token);
        for (int round = 0; round < 2; round++)
        {
            await DueAsync(network, token);
            PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
            Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Timeout, lease.Target, null), clock.Now, "central", token));
        }
        await DueAsync(network, token);
        PingLease final = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAsync(final, policy,
            new(PingOutcome.Timeout, final.Target, null), clock.Now, "central", token));
        await using NetworkDbContext networkDb = network.CreateDbContext();
        Assert.AreEqual(2, await networkDb.PingSamples.CountAsync(x => x.DeviceId == device.Id, token));
        Assert.AreEqual(0, await networkDb.PingStateEvents.CountAsync(x => x.DeviceId == device.Id, token));
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(networkDb.Database.GetConnectionString()).Options;
        await using OperationsDbContext operations = new(options);
        Assert.AreEqual(0, await operations.Set<PingAlert>().CountAsync(token));
        Assert.AreEqual(0, await operations.Set<Notification>().CountAsync(token));
    });

    [TestMethod]
    public Task NotificationRequestRetryIsIdempotentAndRejectsDifferentContent() => WithReusableDatabase(async (_, network, token) =>
    {
        await using NetworkDbContext db = network.CreateDbContext();
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        NotificationWriter writer = new();
        NotificationRequest request = new(Guid.CreateVersion7(), "ping", DateTimeOffset.UtcNow, "Ping 無法連線", "device");
        await writer.WriteAsync(request, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        await writer.WriteAsync(request, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(request with { Detail = "other" },
            db.Database.GetDbConnection(), transaction.GetDbTransaction(), token));
        await transaction.CommitAsync(token);
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(db.Database.GetConnectionString()).Options;
        await using OperationsDbContext operations = new(options);
        Assert.AreEqual(1, await operations.Set<Notification>().CountAsync(token));
        NotificationReader reader = new(new Factory<OperationsDbContext>(() => new OperationsDbContext(options)));
        DateOnly day = DateOnly.FromDateTime(request.OccurredAt.UtcDateTime);
        Assert.HasCount(1, (await reader.GetRecentAsync(new NotificationQuery(1, "ping", day, day), token)).Items);
        Assert.IsEmpty((await reader.GetRecentAsync(new NotificationQuery(1, "sigma", day, day), token)).Items);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.GetRecentAsync(new NotificationQuery(1, Start: day, End: day.AddDays(-1)), token));
    });

    private sealed class FailingTransitionSink : IPingTransitionSink
    {
        public Task RecordAsync(PingTransition transition, System.Data.Common.DbConnection connection,
            System.Data.Common.DbTransaction transaction, CancellationToken token) => throw new InvalidOperationException("Simulated failure");
    }

    [TestMethod]
    public Task PingSettingsAuditCommitsAndRollsBackWithSettings() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        Guid actor = Guid.CreateVersion7();
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        PingSettingsSnapshot initial = await settings.GetAsync(token);
        PingSettingsInput input = new(20, 2, 2, 2, 8, initial.Version);
        PingSettingsSnapshot? saved = await settings.UpdateAsync(input, actor, token);
        Assert.IsNotNull(saved);
        await using NetworkDbContext networkDb = network.CreateDbContext();
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(networkDb.Database.GetConnectionString()).Options;
        OperationAuditQueryService query = new(new Factory<OperationsDbContext>(() => new OperationsDbContext(options)));
        OperationAuditQuery range = new(clock.Now.AddDays(-1), clock.Now.AddDays(1));
        OperationAuditPage? page = await query.QueryPingAsync(range, token);
        Assert.HasCount(1, page.Items);
        Assert.AreEqual(actor, page.Items[0].ActorId);
        Assert.IsNotNull(page.Items[0].PingSettings);
        Assert.AreEqual(initial.IntervalSeconds, page.Items[0].PingSettings!.Previous.IntervalSeconds);
        Assert.AreEqual(20, page.Items[0].PingSettings!.Current.IntervalSeconds);
        Assert.AreEqual(initial.Version, page.Items[0].PingSettings!.PreviousVersion);
        Assert.AreEqual(saved.Version, page.Items[0].PingSettings!.CurrentVersion);
        Assert.IsEmpty((await query.QueryAsync(range, token)).Items);
        Assert.IsNull(await settings.UpdateAsync(input, actor, token));

        await SeedAsync(resources, token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(saved, token);
        DateTimeOffset future = clock.Now.AddHours(1);
        await networkDb.PingTargets.ExecuteUpdateAsync(update => update.SetProperty(x => x.DueAt, future), token);
        PingSettings failing = new(network, clock, new FailingAuditWriter());
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(input with { IntervalSeconds = 30, Version = saved.Version }, actor, token));
        PingSettingsSnapshot afterFailure = await settings.GetAsync(token);
        Assert.AreEqual(saved, afterFailure);
        Assert.HasCount(1, (await query.QueryPingAsync(range, token)).Items);
        Assert.IsTrue(await networkDb.PingTargets.AllAsync(x => x.DueAt == future, token));

        PingSettingsSnapshot?[] concurrent = await Task.WhenAll(
            settings.UpdateAsync(input with { IntervalSeconds = 40, Version = saved.Version }, actor, token),
            settings.UpdateAsync(input with { IntervalSeconds = 50, Version = saved.Version }, actor, token));
        Assert.ContainsSingle(x => x is not null, concurrent);
        Assert.HasCount(2, (await query.QueryPingAsync(range, token)).Items);

        await networkDb.Database.ExecuteSqlRawAsync("""
            UPDATE operations.AuditEvents SET Details = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(Details,
                '$.Previous.RawRetentionDays', NULL), '$.Previous.RollupRetentionDays', NULL),
                '$.Current.RawRetentionDays', NULL), '$.Current.RollupRetentionDays', NULL) WHERE Kind = 2
            """, token);
        OperationAuditPage legacy = await query.QueryPingAsync(range, token);
        Assert.HasCount(2, legacy.Items);
        Assert.IsTrue(legacy.Items.All(x => x.PingSettings is not null && x.PingSettings.Current.RawRetentionDays is null));
        await networkDb.Database.ExecuteSqlAsync($"UPDATE operations.AuditEvents SET Details = {"{\"Current\":{}}"} WHERE Kind = 2", token);
        OperationAuditPage damaged = await query.QueryPingAsync(range, token);
        Assert.HasCount(2, damaged.Items);
        Assert.IsTrue(damaged.Items.All(x => x.PingSettings is null));
    });

    [TestMethod]
    public Task PooledContext_ClosesConnectionsAfterPingClaimAndSpeedSettings() => WithDatabase(async (resources, network, token) =>
    {
        string connection;
        await using (NetworkDbContext db = network.CreateDbContext()) connection = db.Database.GetDbConnection().ConnectionString;
        ServiceCollection services = new();
        services.AddModuleSqlServer<NetworkDbContext>(connection, "network", pooled: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<NetworkDbContext> pooled = provider.GetRequiredService<IDbContextFactory<NetworkDbContext>>();
        NetworkDbContext original;
        await using (NetworkDbContext db = await pooled.CreateDbContextAsync(token)) original = db;

        PingSettings settings = new(pooled, TimeProvider.System, new Vigiloom.Operations.Application.OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(pooled, new TestDevicePingSource(resources), TimeProvider.System);
        await store.ClaimAsync(policy, token);
        await using (NetworkDbContext db = await pooled.CreateDbContextAsync(token))
        {
            Assert.AreSame(original, db);
            Assert.AreEqual(ConnectionState.Closed, db.Database.GetDbConnection().State);
        }
        await new SpeedSettings(pooled, new Vigiloom.Operations.Application.OperationAuditWriter()).GetAsync(token);
        await using (NetworkDbContext db = await pooled.CreateDbContextAsync(token))
        {
            Assert.AreSame(original, db);
            Assert.AreEqual(ConnectionState.Closed, db.Database.GetDbConnection().State);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE network.PingTargets", token);
        }
        await Assert.ThrowsAsync<SqlException>(() => store.ClaimAsync(policy, token));
        await using NetworkDbContext afterFailure = await pooled.CreateDbContextAsync(token);
        Assert.AreSame(original, afterFailure);
        Assert.AreEqual(ConnectionState.Closed, afterFailure.Database.GetDbConnection().State);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task LeasesSamplesTransitionsAndStaleness(bool snapshotReads) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        TestClock? clock = new();
        (Device device, Device other) = await SeedAsync(resources, token);
        TestDevicePingSource source = new(resources);
        PingStore store = new(network, source, clock);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        IReadOnlyList<PingLease>[] competing = await Task.WhenAll(store.ClaimAsync(policy, token), store.ClaimAsync(policy, token));
        PingLease[] leases = competing.SelectMany(x => x).ToArray();
        Assert.HasCount(3, leases, "Both device modes and the additional target must be scheduled.");
        Assert.HasCount(3, leases.Select(x => (x.DeviceId, x.Target)).Distinct());
        foreach (PingLease? lease in leases) Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Timeout, lease.Target, null), clock.Now, "central", token));
        foreach (int round in Enumerable.Range(0, 2))
        {
            await DueAsync(network, token);
            foreach (PingLease? lease in await store.ClaimAsync(policy, token))
                Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Timeout, lease.Target, null), clock.Now, "central", token));
        }
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            Assert.AreEqual(9, await db.PingSamples.CountAsync(token));
            Assert.AreEqual(3, await db.PingStateEvents.CountAsync(token));
            Assert.IsTrue(await db.PingTargets.AllAsync(x => x.State == Reachability.Unreachable, token));
            Assert.IsTrue(await db.PingSamples.AllAsync(x => x.LatencyMilliseconds == null && !x.Succeeded && x.Generation != null && x.Target != null, token));
        }
        for (int round = 0; round < 2; round++)
        {
            await DueAsync(network, token);
            foreach (PingLease? lease in await store.ClaimAsync(policy, token))
                Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, lease.Target, 1.25), clock.Now, "central", token));
        }
        DevicePingStatus status = await store.GetStatusAsync(device.Id, [device.Address], Convert.ToBase64String(device.Version), token);
        Assert.AreEqual(Reachability.Reachable, status.Targets[0].State);
        Assert.AreEqual(1.25, status.Targets[0].LatencyMilliseconds);
        clock.Now = clock.Now.AddSeconds(91);
        DevicePingStatus stale = await store.GetStatusAsync(device.Id, [device.Address], Convert.ToBase64String(device.Version), token);
        Assert.IsTrue(stale.Targets[0].Stale);
        Assert.AreEqual(Reachability.Unknown, stale.Targets[0].State);
        Assert.AreEqual("資料過期", stale.Targets[0].DisplayState);
        Assert.AreEqual(other.Id, (await store.GetStatusAsync(other.Id, [other.Address], Convert.ToBase64String(other.Version), token)).DeviceId);
    }, snapshotReads);

    [TestMethod]
    public Task SeparateWorkersReclaimExpiredPingLease() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        await SeedAsync(resources, token);
        PingStore first = new(network, new TestDevicePingSource(resources), clock);
        PingStore second = new(network, new TestDevicePingSource(resources), clock);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        await first.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        PingLease original = Assert.ContainsSingle(await first.ClaimAsync(policy, 1, null, token));
        IReadOnlyList<PingLease> other = await second.ClaimAsync(policy, 8, null, token);
        Assert.DoesNotContain(item => item.DeviceId == original.DeviceId && item.Target == original.Target, other);
        await using (NetworkDbContext db = network.CreateDbContext())
            await db.Database.ExecuteSqlAsync($"UPDATE network.PingTargets SET LeaseUntil = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE DeviceId = {original.DeviceId} AND Target = {original.Target}", token);
        PingLease recovered = Assert.ContainsSingle(await second.ClaimAsync(policy, 1, null, token));
        Assert.AreEqual(original.DeviceId, recovered.DeviceId);
        Assert.AreEqual(original.Target, recovered.Target);
        Assert.IsGreaterThan(original.Generation, recovered.Generation);
        Assert.IsFalse(await first.CommitAsync(original, policy, new(PingOutcome.Success, original.Target, 1), clock.Now, "central", token));
        Assert.IsTrue(await second.CommitAsync(recovered, policy, new(PingOutcome.Success, recovered.Target, 1), clock.Now, "central", token));
    });

    [TestMethod]
    public Task PingRetention_PreviewsAndAuditsShortenedPolicy() => WithReusableDatabase(async (resources, network, token) =>
    {
        (Device device, Device _) = await SeedAsync(resources, token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PingSettings ping = new(network, TimeProvider.System, new OperationAuditWriter());
        EphemeralDataProtectionProvider protection = new();
        PingRetentionSettings retention = new(network, ping, new OperationAuditWriter(), protection);
        PingRetentionSnapshot initial = await retention.GetAsync(token);
        Assert.AreEqual(30, initial.RawDays);
        Assert.AreEqual(365, initial.RollupDays);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.AddRange(new PingSample(device.Id, "central", now.AddDays(-40), now.AddDays(-40), true, 1),
                new PingSample(device.Id, "central", now.AddDays(-10), now.AddDays(-10), true, 2));
            await db.SaveChangesAsync(token);
        }
        Assert.AreEqual(2, await new PingRollupBackfill(network).RunBatchAsync(token));
        Guid actor = Guid.CreateVersion7();
        PingRetentionPreviewRequest input = new(20, 300, initial.Version);
        PingRetentionPreview? preview = await retention.PreviewAsync(input, actor, token);
        Assert.IsNotNull(preview);
        Assert.AreEqual(1L, preview.Samples);
        Assert.AreEqual(0L, preview.Rollups);
        await Assert.ThrowsAsync<ArgumentException>(() => retention.UpdateAsync(new(20, 300, initial.Version, null), actor, token));
        await Assert.ThrowsAsync<ArgumentException>(() => retention.UpdateAsync(new(20, 300, initial.Version, preview.ConfirmationToken), Guid.CreateVersion7(), token));
        PingRetentionSnapshot? saved = await retention.UpdateAsync(new(20, 300, initial.Version, preview.ConfirmationToken), actor, token);
        Assert.IsNotNull(saved);
        Assert.AreEqual(20, saved.RawDays);
        Assert.IsNull(await retention.UpdateAsync(new(20, 300, initial.Version, preview.ConfirmationToken), actor, token));
        await using NetworkDbContext networkDb = network.CreateDbContext();
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(networkDb.Database.GetConnectionString()).Options;
        OperationAuditQueryService audit = new(new Factory<OperationsDbContext>(() => new OperationsDbContext(options)));
        OperationAuditPage page = await audit.QueryPingAsync(new(now.AddDays(-1), now.AddDays(1)), token);
        Assert.HasCount(1, page.Items);
        PingSettingsChanged? change = page.Items[0].PingSettings;
        Assert.IsNotNull(change);
        Assert.AreEqual(30, change.Previous.RawRetentionDays);
        Assert.AreEqual(20, change.Current.RawRetentionDays);
        Assert.AreEqual(365, change.Previous.RollupRetentionDays);
        Assert.AreEqual(300, change.Current.RollupRetentionDays);
        PingRetentionPreview? next = await retention.PreviewAsync(new(10, 300, saved.Version), actor, token);
        Assert.IsNotNull(next);
        PingRetentionSettings failing = new(network, ping, new FailingAuditWriter(), protection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(new(10, 300, saved.Version, next.ConfirmationToken), actor, token));
        Assert.AreEqual(saved, await retention.GetAsync(token));
    });

    [TestMethod]
    public Task PingRetention_ConcurrentCleanupProcessesAllExpiredRows() => WithReusableDatabase(async (resources, network, token) =>
    {
        (Device device, Device _) = await SeedAsync(resources, token);
        DateTimeOffset at = DateTimeOffset.UtcNow.AddDays(-40);
        PingSettings settings = new(network, TimeProvider.System, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            for (int index = 1; index <= 501; index++)
                db.PingSamples.Add(new PingSample(device.Id, "bulk", null, "central", index, at, at, PingOutcome.Success, 1));
            await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlRawAsync("UPDATE [network].[PingSamples] SET [Aggregated] = 1 WHERE [Target] = N'bulk'", token);
        }
        PingRetentionCleanup cleanup = new(network, settings);
        (long Samples, long Rollups)[] results = await Task.WhenAll(cleanup.RunAsync(token), cleanup.RunAsync(token));
        Assert.AreEqual(501L, results.Sum(x => x.Samples));
        await using NetworkDbContext verify = network.CreateDbContext();
        Assert.AreEqual(0, await verify.PingSamples.CountAsync(x => x.Target == "bulk", token));
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Commit_FencesPolicyUntilSampleIsSaved(bool snapshotReads) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        PingMeasurement measurement = new(PingOutcome.Success, lease.Target, 5);
        Assert.IsFalse(await store.CommitAsync(lease, policy with { Version = policy.Version + " " }, measurement, clock.Now, "central", token));

        await using NetworkDbContext db = network.CreateDbContext();
        PauseFirstRollup gate = new();
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(db.Database.GetConnectionString()).AddInterceptors(gate).Options;
        PingStore tested = new(new PooledDbContextFactory<NetworkDbContext>(options), new TestDevicePingSource(resources), clock);
        const string update = "UPDATE network.PingSettings WITH (NOWAIT) SET IntervalSeconds = IntervalSeconds WHERE Name = N'central'";
        Task<bool> commit = tested.CommitAsync(lease, policy, measurement, clock.Now, "central", token);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            SqlException locked = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(update, token));
            Assert.AreEqual(1222, locked.Number);
        }
        finally
        {
            gate.Release.TrySetResult();
            await commit;
        }
        Assert.IsTrue(await commit);
        Assert.AreEqual(1, await db.Database.ExecuteSqlRawAsync(update, token));
    }, snapshotReads);

    [TestMethod]
    public Task FencingDeviceChangesAndSettingsConflicts() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        await store.ReconcileAsync(policy, token); await DueAsync(network, token);
        PingLease original = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await using (NetworkDbContext db = network.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE network.PingTargets SET LeaseUntil = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))", token);
        PingLease renewed = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        Assert.IsFalse(await store.CommitAsync(original, policy, new(PingOutcome.Success, "127.0.0.1", 0), clock.Now, "central", token));
        Assert.IsTrue(await store.CommitAsync(renewed, policy, new(PingOutcome.Success, "127.0.0.1", 0), clock.Now, "central", token));
        Assert.IsFalse(await store.CommitAsync(renewed, policy, new(PingOutcome.Success, "127.0.0.1", 0), clock.Now, "central", token));
        await DueAsync(network, token);
        PingLease beforeChange = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            current.Update(current.Name, "127.0.0.2", current.DeepMonitoring, true, clock.Now);
            await db.SaveChangesAsync(token);
        }
        Assert.IsFalse(await store.IsCurrentAsync(beforeChange, token));
        Assert.IsFalse(await store.CommitAsync(beforeChange, policy, new(PingOutcome.Success, "127.0.0.1", 0), clock.Now, "central", token));
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        PingLease newTarget = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        PingSettingsInput changed = new(10, 1, 2, 1, 4, policy.Version);
        Assert.IsNotNull(await settings.UpdateAsync(changed, Guid.CreateVersion7(), token));
        Assert.IsNull(await settings.UpdateAsync(changed, Guid.CreateVersion7(), token));
        Assert.IsFalse(await store.CommitAsync(newTarget, policy, new(PingOutcome.Success, "127.0.0.2", 1), clock.Now, "central", token));
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(1, await check.PingSamples.CountAsync(x => x.DeviceId == device.Id, token));
        Assert.AreEqual("127.0.0.1", (await check.PingSamples.SingleAsync(x => x.DeviceId == device.Id, token)).Target);
    });

    [TestMethod]
    public Task DeletedDeviceHistoryAndOutstandingWorkCannotReturn() => WithReusableDatabase(async (resources, network, token) =>
    {
        (Device device, Device sibling) = await SeedAsync(resources, token);
        TestClock clock = new();
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        DeviceChangeHandler handler = new(settings, store);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        foreach (PingLease lease in await store.ClaimAsync(policy, token))
            Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, lease.Target, 1), clock.Now, "central", token));
        await DueAsync(network, token);
        PingLease outstanding = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        DeviceDeleted deleted = new(device.Id, []);
        ServiceWork message = new(nameof(DeviceDeleted), JsonSerializer.Serialize(deleted), Guid.CreateVersion7().ToString("D"));
        await handler.ExecuteAsync(message, token);
        await handler.ExecuteAsync(message, token);
        // The source still exposes the old snapshot, as a refresh already in flight could.
        await store.ReconcileAsync(policy, token);
        Assert.IsFalse(await store.CommitAsync(outstanding, policy, new(PingOutcome.Success, outstanding.Target, 1), clock.Now, "central", token));
        await using NetworkDbContext db = network.CreateDbContext();
        Assert.IsFalse(await db.PingTargets.AnyAsync(x => x.DeviceId == device.Id, token));
        Assert.IsFalse(await db.PingStateEvents.AnyAsync(x => x.DeviceId == device.Id, token));
        Assert.IsFalse(await db.PingRollups.AnyAsync(x => x.DeviceId == device.Id, token));
        Assert.IsFalse(await db.PingSamples.AnyAsync(x => x.DeviceId == device.Id, token));
        Assert.IsTrue(await db.PingSamples.AnyAsync(x => x.DeviceId == sibling.Id, token));
        Assert.IsTrue(await db.PingRollups.AnyAsync(x => x.DeviceId == sibling.Id, token));
    });

    [TestMethod]
    public Task DeviceChangeDisablesTargetsAndIgnoresStaleNotifications() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock, [new PingAlertSink()]);
        await store.ReconcileAsync(policy, token);
        byte[] oldVersion;
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(item => item.Id == device.Id, token);
            oldVersion = current.Version.ToArray();
            current.Update(current.Name, current.Address, false, false, clock.Now);
            await db.SaveChangesAsync(token);
            device = current;
        }
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            PingTargetState? state = await db.PingTargets.SingleAsync(item => item.DeviceId == device.Id, token);
            state.State = Reachability.Unreachable;
            await db.SaveChangesAsync(token);
        }
        await store.RefreshDeviceAsync(device.Id, device.Version, policy, token);
        await store.RefreshDeviceAsync(device.Id, oldVersion, policy, token);
        await using NetworkDbContext result = network.CreateDbContext();
        PingTargetState target = await result.PingTargets.SingleAsync(item => item.DeviceId == device.Id, token);
        Assert.IsFalse(target.Enabled);
        Assert.AreEqual(Reachability.Unknown, target.State);
        Assert.AreSequenceEqual(device.Version, target.DeviceVersion);
        Assert.AreEqual(1, await result.PingStateEvents.CountAsync(item => item.DeviceId == device.Id, token));
    });

    [TestMethod]
    public Task ConcurrentDeviceRefreshDoesNotDiscardTheRestOfTheCatalogPage() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device router, Device server) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        await using NetworkDbContext setup = network.CreateDbContext();
        PauseReconciliation gate = new();
        Factory<NetworkDbContext> paused = new(() => new NetworkDbContext(new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(setup.Database.GetConnectionString(), sql => sql.UseCompatibilityLevel(150))
            .AddInterceptors(gate).Options));
        TestDevicePingSource source = new(resources);
        PingStore full = new(paused, source, clock);
        PingStore refresh = new(network, source, clock);
        Task<string?> reconciliation = full.ReconcileAsync(policy, token);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            await refresh.RefreshDeviceAsync(router.Id, router.Version, policy, token);
        }
        finally
        {
            gate.Release.TrySetResult();
            await reconciliation;
        }
        await using NetworkDbContext check = network.CreateDbContext();
        PingTargetState[] persisted = await check.PingTargets.AsNoTracking().ToArrayAsync(token);
        Assert.HasCount(3, persisted);
        Assert.AreEqual(router.Address, Assert.ContainsSingle(persisted.Where(x => x.DeviceId == router.Id)).Target);
        Assert.AreEqual(2, persisted.Count(x => x.DeviceId == server.Id && x.Enabled));
        Assert.IsTrue(persisted.All(x => x.Generation == 0));
    });

    [TestMethod]
    public Task ReconciliationDetectsConcurrentTransition() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(await settings.GetAsync(token), token);
        await using NetworkDbContext stale = network.CreateDbContext();
        PingTargetState? old = await stale.PingTargets.SingleAsync(item => item.DeviceId == device.Id, token);
        await using (NetworkDbContext current = network.CreateDbContext())
        {
            PingTargetState? state = await current.PingTargets.SingleAsync(item => item.DeviceId == device.Id, token);
            state.LastTransitionGeneration = 1;
            await current.SaveChangesAsync(token);
        }
        old.Generation++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(token));
    });

    private sealed class PauseReconciliation : DbTransactionInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [TestMethod]
    public Task ChangedDevicePublishesUnknownTransition() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock, [new PingAlertSink()]);
        await store.ReconcileAsync(policy, token);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            PingTargetState? target = await db.PingTargets.SingleAsync(item => item.DeviceId == device.Id, token);
            target.State = Reachability.Unreachable;
            await db.SaveChangesAsync(token);
        }
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(item => item.Id == device.Id, token);
            current.Update(current.Name, "127.0.0.3", false, true, clock.Now);
            await db.SaveChangesAsync(token);
        }
        await store.ReconcileAsync(policy, token);
        await using NetworkDbContext result = network.CreateDbContext();
        PingStateEvent change = await result.PingStateEvents.SingleAsync(item => item.DeviceId == device.Id, token);
        Assert.AreEqual(Reachability.Unreachable, change.Previous);
        Assert.AreEqual(Reachability.Unknown, change.Current);
        PingTargetState oldTarget = await result.PingTargets.SingleAsync(item => item.DeviceId == device.Id && item.Target == "127.0.0.1", token);
        Assert.AreEqual(change.Generation, oldTarget.LastTransitionGeneration);
    });

    [TestMethod]
    public Task RunnerRefillsSlotsWithoutWaitingForSlowTargets() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            for (int i = 1; i <= 10; i++) db.Devices.Add(new Device($"Device {i}", $"127.0.0.{i}", false, clock.Now));
            await db.SaveChangesAsync(token);
        }
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot? policy = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new PingSettingsInput(policy.IntervalSeconds, policy.TimeoutSeconds,
            policy.FailureThreshold, policy.SuccessThreshold, 8, policy.Version), Guid.CreateVersion7(), token));
        policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        SlowFirstProbe probe = new();
        Task run = new PingRunner(settings, store, probe, clock).RunOnceAsync(token);
        try { await probe.NinthStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), token); }
        finally { probe.Release.TrySetResult(); await run; }
        Assert.AreEqual(10, probe.Calls);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RunnerPicksUpSkippedTargetOnNextPoll(bool snapshotReads) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        (Device locked, Device available) = await SeedAsync(resources, token);
        PingSettings settings = new(network, TimeProvider.System, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), TimeProvider.System);
        await store.ReconcileAsync(await settings.GetAsync(token), token);
        await DueAsync(network, token);
        CountingProbe probe = new();
        PingRunner runner = new(settings, store, probe, TimeProvider.System);
        await using NetworkDbContext db = network.CreateDbContext();
        await using (IDbContextTransaction owner = await db.Database.BeginTransactionAsync(token))
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE network.PingTargets WITH (ROWLOCK) SET Generation = Generation + 1
                WHERE DeviceId = {locked.Id}
                """, token);
            await runner.RunOnceAsync(token, "current", refreshCatalog: false);
            Assert.AreEqual(2, probe.Calls);
            Assert.AreEqual(2, await db.PingSamples.CountAsync(x => x.DeviceId == available.Id, token));
            await owner.RollbackAsync(token);
        }
        await runner.RunOnceAsync(token, "current", refreshCatalog: false);
        Assert.AreEqual(3, probe.Calls);
        Assert.AreEqual(1, await db.PingSamples.CountAsync(x => x.DeviceId == locked.Id, token));
        Assert.IsTrue(await db.PingTargets.AllAsync(x => x.Generation == 1 && x.LeaseUntil == null, token));
    }, snapshotReads);

    [TestMethod]
    public Task RunnerSamplesEachConfiguredTargetExactlyOnce() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter()); await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token); await DueAsync(network, token);
        CountingProbe probe = new();
        PingRunner runner = new(settings, store, probe, clock);
        Assert.AreEqual("current", await runner.RunOnceAsync(token, "current", refreshCatalog: false));
        Assert.AreEqual(3, probe.Calls);
        await runner.RunOnceAsync(token);
        Assert.AreEqual(3, probe.Calls, "A subsequent scan must not resend work before its due time.");
        await using NetworkDbContext db = network.CreateDbContext();
        Assert.AreEqual(3, await db.PingSamples.CountAsync(token));
        Assert.AreEqual(3L, await db.PingRollups.SumAsync(x => x.Attempts, token));
        Assert.IsTrue(await db.PingSamples.AllAsync(x => x.Aggregated, token));
        await using (ResourcesDbContext resource = resources.CreateDbContext())
        {
            Device current = await resource.Devices.SingleAsync(x => x.Id == device.Id, token);
            current.Archive(clock.Now); await resource.SaveChangesAsync(token);
        }
        await DueAsync(network, token);
        Assert.AreEqual("current", await runner.RunOnceAsync(token, "current", refreshCatalog: false));
        Assert.AreEqual(5, probe.Calls, "Archiving one device must stop only its own target.");
    });

    [TestMethod]
    [DataRow("disable")]
    [DataRow("archive")]
    [DataRow("remove-target")]
    public Task DeviceLifecycleRejectsAlreadyClaimedWork(string change) => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device _, Device device) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter()); await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token); await DueAsync(network, token);
        PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id && x.Target == "::1");
        Assert.IsTrue(await store.IsCurrentAsync(lease, token));
        TestDevicePingSource source = new(resources);
        PingTargetVerification verification = new(lease.DeviceId, lease.DeviceVersion, lease.Target);
        Assert.IsNotNull(await source.VerifyAsync(verification, token));
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            if (change == "archive") current.Archive(clock.Now);
            else if (change == "disable") current.Update(current.Name, current.Address, current.DeepMonitoring, false, clock.Now);
            else
            {
                db.DeviceTargets.Remove(await db.DeviceTargets.SingleAsync(x => x.DeviceId == device.Id, token));
                current.Update(current.Name, current.Address, current.DeepMonitoring, true, clock.Now);
            }
            await db.SaveChangesAsync(token);
        }
        Assert.IsFalse(await store.IsCurrentAsync(lease, token));
        Assert.IsNull(await source.VerifyAsync(verification, token));
        Assert.IsFalse(await store.CommitAsync(lease, policy, new(PingOutcome.Success, "::1", 0), clock.Now, "central", token));
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(0, await check.PingSamples.CountAsync(token));
    });

    [TestMethod]
    public Task BadTargetIsRecordedWithoutPreventingOtherTargets() => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            current.Update(current.Name, "never-resolves.invalid", false, true, clock.Now);
            await db.SaveChangesAsync(token);
        }
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter()); await settings.EnsureAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(await settings.GetAsync(token), token); await DueAsync(network, token);
        PingRunner runner = new(settings, store, new MixedProbe(), clock);
        await runner.RunOnceAsync(token);
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(3, await check.PingSamples.CountAsync(token));
        Assert.AreEqual(2, await check.PingSamples.CountAsync(x => x.Succeeded, token));
        PingSample failure = await check.PingSamples.SingleAsync(x => x.DeviceId == device.Id, token);
        Assert.AreEqual(PingOutcome.DnsError, failure.Outcome);
        Assert.IsNull(failure.LatencyMilliseconds);
        Assert.AreEqual(Reachability.Unknown, (await check.PingTargets.SingleAsync(x => x.DeviceId == device.Id, token)).State);
    });

    [TestMethod]
    public Task NativeUnspecifiedTargetDoesNotAbortOtherDevices() => WithDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        await using (ResourcesDbContext db = resources.CreateDbContext())
        {
            Device current = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            current.Update(current.Name, "0.0.0.0", false, true, clock.Now);
            await db.SaveChangesAsync(token);
        }
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter()); await settings.EnsureAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(await settings.GetAsync(token), token); await DueAsync(network, token);
        await new PingRunner(settings, store, new SystemPingProbe(), clock).RunOnceAsync(token);
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(3, await check.PingSamples.CountAsync(token));
        Assert.AreEqual(2, await check.PingSamples.CountAsync(x => x.Succeeded, token));
        Assert.AreEqual(PingOutcome.MonitorError, (await check.PingSamples.SingleAsync(x => x.DeviceId == device.Id, token)).Outcome);
    });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task StaleGapBreaksReachabilityAndConsecutiveSuccess(bool wasReachable) => WithReusableDatabase(async (resources, network, token) =>
    {
        TestClock? clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new Vigiloom.Operations.Application.OperationAuditWriter()); await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token);
        for (int i = 0; i < (wasReachable ? 2 : 1); i++)
        {
            await DueAsync(network, token);
            PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
            Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, "127.0.0.1", 1), clock.Now, "central", token));
        }
        clock.Now = clock.Now.AddSeconds(91);
        DevicePingStatus stale = await store.GetStatusAsync(device.Id, [device.Address], Convert.ToBase64String(device.Version), token);
        Assert.IsTrue(stale.Targets[0].Stale);
        await DueAsync(network, token);
        PingLease fresh = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        PingOutcome outcome = wasReachable ? PingOutcome.Timeout : PingOutcome.Success;
        Assert.IsTrue(await store.CommitAsync(fresh, policy, new(outcome, "127.0.0.1", wasReachable ? null : 1), clock.Now, "central", token));
        DevicePingStatus status = await store.GetStatusAsync(device.Id, [device.Address], Convert.ToBase64String(device.Version), token);
        Assert.IsFalse(status.Targets[0].Stale);
        Assert.AreEqual(Reachability.Unknown, status.Targets[0].State, "Old evidence must not bridge a stale gap.");
        if (!wasReachable)
        {
            await DueAsync(network, token);
            PingLease next = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
            Assert.IsTrue(await store.CommitAsync(next, policy, new(PingOutcome.Success, "127.0.0.1", 1), clock.Now, "central", token));
            Assert.AreEqual(Reachability.Reachable, (await store.GetStatusAsync(device.Id, [device.Address], Convert.ToBase64String(device.Version), token)).Targets[0].State);
        }
    });

    private sealed class MixedProbe : IPingProbe
    {
        public Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token) =>
            Task.FromResult(target.EndsWith(".invalid", StringComparison.Ordinal)
                ? new PingMeasurement(PingOutcome.DnsError, null, null) : new(PingOutcome.Success, target, 1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PingRetention_PreservesPendingSamplesAndTheirRollups(bool snapshotReads) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        (Device device, Device _) = await SeedAsync(resources, token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset aligned = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300);
        DateTimeOffset veryOld = aligned.AddDays(-400);
        DateTimeOffset old = aligned.AddDays(-60);
        DateTimeOffset recent = aligned.AddDays(-10);
        PingSettings settings = new(network, TimeProvider.System, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.AddRange(
                new PingSample(device.Id, "router", null, "central", 1, veryOld, veryOld, PingOutcome.Success, 1),
                new PingSample(device.Id, "router", null, "central", 2, old, old, PingOutcome.Success, 2),
                new PingSample(device.Id, "router", null, "central", 3, recent, recent, PingOutcome.Success, 3),
                new PingSample(device.Id, "central", veryOld, veryOld, true, 7));
            await db.SaveChangesAsync(token);
        }
        PingRollupBackfill backfill = new(network);
        Assert.AreEqual(4, await backfill.RunBatchAsync(token));
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.Add(new PingSample(device.Id, "router", null, "central", 4, veryOld.AddMinutes(1), veryOld, PingOutcome.Success, 4));
            db.PingSamples.Add(new PingSample(device.Id, "central", veryOld.AddMinutes(1), veryOld, true, 8));
            await db.SaveChangesAsync(token);
        }
        PingRetentionCleanup cleanup = new(network, settings);
        Assert.AreEqual((3L, 0L), await cleanup.RunAsync(token));
        await using (NetworkDbContext check = network.CreateDbContext())
        {
            Assert.AreEqual(3, await check.PingSamples.CountAsync(token));
            Assert.AreEqual(4, await check.PingRollups.CountAsync(token));
            Assert.IsTrue(await check.PingSamples.AnyAsync(x => !x.Aggregated && x.OccurredAt == veryOld.AddMinutes(1), token));
        }
        Assert.AreEqual(2, await backfill.RunBatchAsync(token));
        Assert.AreEqual((2L, 2L), await cleanup.RunAsync(token));
        await using NetworkDbContext final = network.CreateDbContext();
        Assert.AreEqual(1, await final.PingSamples.CountAsync(token));
        Assert.AreEqual(2, await final.PingRollups.CountAsync(token));
        Assert.IsFalse(await final.PingRollups.AnyAsync(x => x.WindowStart == veryOld, token));
        Assert.IsTrue(await final.PingRollups.AnyAsync(x => x.WindowStart == old, token));
    }, snapshotReads);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RollupBackfill_IsIdempotentAndPreservesLegacyAndOutcomeSemantics(bool snapshotReads) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        (Device device, Device _) = await SeedAsync(resources, token);
        DateTimeOffset start = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.AddRange(
                new PingSample(device.Id, "central", start.AddMinutes(1), start.AddMinutes(2), true, 10),
                new PingSample(device.Id, "central", start.AddMinutes(2), start.AddMinutes(3), false, null),
                new PingSample(device.Id, "router", null, "central", 1, start.AddMinutes(4), start.AddMinutes(5), PingOutcome.Success, 30),
                new PingSample(device.Id, "router", null, "central", 2, start.AddMinutes(5), start.AddMinutes(6), PingOutcome.Timeout, null),
                new PingSample(device.Id, "router", null, "central", 3, start.AddMinutes(4), start.AddMinutes(7), PingOutcome.DnsError, null),
                new PingSample(device.Id, "extreme", null, "central", 1, start.AddMinutes(1), start.AddMinutes(1), PingOutcome.Success, 1e308),
                new PingSample(device.Id, "extreme", null, "central", 2, start.AddMinutes(2), start.AddMinutes(2), PingOutcome.Success, 1e308));
            await db.SaveChangesAsync(token);
        }
        PingRollupBackfill backfill = new(network);
        PingHistoryPage pending = await new PingHistoryReader(network).QueryAsync(new(device.Id, start, start.AddMinutes(10), "router", "central"), token);
        Assert.IsTrue(pending.RollupsPending);
        Assert.AreEqual(3L, pending.Total);
        await Task.WhenAll(backfill.RunBatchAsync(token), backfill.RunBatchAsync(token));
        Assert.AreEqual(0, await backfill.RunBatchAsync(token));
        await using NetworkDbContext check = network.CreateDbContext();
        PingRollup[] rows = await check.PingRollups.AsNoTracking().OrderBy(x => x.WindowStart).ThenBy(x => x.Target).ToArrayAsync(token);
        Assert.HasCount(4, rows);
        PingRollup legacy = rows.Single(x => x.Target is null);
        Assert.AreEqual(2L, legacy.Attempts); Assert.AreEqual(1L, legacy.Successes); Assert.AreEqual(1L, legacy.UnknownFailures);
        Assert.AreEqual(10d, legacy.LatencySum);
        PingRollup current = rows.Single(x => x.Target == "router" && x.WindowStart == start);
        Assert.AreEqual(2L, current.Attempts); Assert.AreEqual(1L, current.Successes); Assert.AreEqual(1L, current.DnsErrors);
        Assert.AreEqual(30d, current.LatencyMin); Assert.AreEqual(30d, current.LatencyMax);
        Assert.AreEqual(1L, rows.Single(x => x.WindowStart == start.AddMinutes(5)).Timeouts);
        Assert.IsTrue(await check.PingSamples.AllAsync(x => x.Aggregated, token));
        PingHistoryPage history = await new PingHistoryReader(network).QueryAsync(new(device.Id, start, start.AddMinutes(10), "router", "central"), token);
        Assert.AreEqual(3L, history.Total);
        Assert.HasCount(2, history.Buckets);
        Assert.AreEqual(30d, history.Buckets[0].AverageMilliseconds);
        Assert.IsNull(history.Buckets[1].AverageMilliseconds);
        Assert.IsFalse(history.RollupsPending);
        Assert.Contains(x => x.Target is null && x.Location == "central", history.Options);
        Assert.Contains(x => x.Target == "router" && x.Location == "central", history.Options);
        PingHistoryPage extreme = await new PingHistoryReader(network).QueryAsync(new(device.Id, start, start.AddMinutes(10), "extreme", "central"), token);
        Assert.IsTrue(extreme.Buckets[0].LatencyOverflow);
        Assert.IsNull(extreme.Buckets[0].AverageMilliseconds);
        await check.PingSamples.Where(x => x.DeviceId == device.Id && x.Target == "router").ExecuteDeleteAsync(token);
        PingHistoryPage afterRawRemoval = await new PingHistoryReader(network).QueryAsync(new(device.Id, start, start.AddMinutes(10), "router", "central"), token);
        Assert.AreEqual(0L, afterRawRemoval.Total);
        Assert.HasCount(2, afterRawRemoval.Buckets);
        Assert.AreEqual(start.AddMinutes(5), afterRawRemoval.LastObservedAt);
        Assert.Contains(x => x.Target == "router", afterRawRemoval.Options);
    }, snapshotReads);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PingSampleAndRollup_RollBackTogether(bool snapshotReads) => WithDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token);
        await DueAsync(network, token);
        PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await using (NetworkDbContext db = network.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [network].[PingRollups] ADD CONSTRAINT [CK_TestRejectPingRollup] CHECK ([Attempts] < 0)", token);
        DbUpdateException failed = await Assert.ThrowsAsync<DbUpdateException>(() => store.CommitAsync(lease, policy, new(PingOutcome.Success, "127.0.0.1", 10), clock.Now, "central", token));
        Assert.IsInstanceOfType<SqlException>(failed.InnerException);
        Assert.AreEqual(547, ((SqlException)failed.InnerException).Number);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            Assert.AreEqual(0, await db.PingSamples.CountAsync(token));
            Assert.AreEqual(0, await db.PingRollups.CountAsync(token));
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [network].[PingRollups] DROP CONSTRAINT [CK_TestRejectPingRollup]", token);
        }
        Assert.IsTrue(await store.CommitAsync(lease, policy, new(PingOutcome.Success, "127.0.0.1", 10), clock.Now, "central", token));
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(1, await check.PingSamples.CountAsync(token));
        Assert.AreEqual(1L, (await check.PingRollups.SingleAsync(token)).Attempts);
    }, snapshotReads);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task PingLiveWriteAndBackfill_KeepBothSamples(bool snapshotReads, bool forceConflict) => WithOptionalSnapshotDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore store = new(network, new TestDevicePingSource(resources), clock);
        await store.ReconcileAsync(policy, token); await DueAsync(network, token);
        PingLease lease = (await store.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.Add(new PingSample(device.Id, lease.Target, "127.0.0.1", "central", lease.Generation + 1000,
                clock.Now, clock.Now, PingOutcome.Success, 10));
            await db.SaveChangesAsync(token);
        }
        PingRollupBackfill backfill = new(network);
        PingMeasurement measurement = new(PingOutcome.Success, "127.0.0.1", 30);
        if (forceConflict)
        {
            await using NetworkDbContext db = network.CreateDbContext();
            BackfillBeforeSave interceptor = new(backfill);
            DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>()
                .UseSqlServer(db.Database.GetConnectionString()).AddInterceptors(interceptor).Options;
            PingStore competing = new(new PooledDbContextFactory<NetworkDbContext>(options), new TestDevicePingSource(resources), clock);
            Assert.IsTrue(await competing.CommitAsync(lease, policy, measurement, clock.Now, "central", token));
            Assert.AreEqual(2, interceptor.Attempts);
        }
        else
        {
            Task<bool> live = store.CommitAsync(lease, policy, measurement, clock.Now, "central", token);
            await Task.WhenAll(live, backfill.RunBatchAsync(token));
            Assert.IsTrue(await live);
        }
        await using NetworkDbContext check = network.CreateDbContext();
        Assert.AreEqual(2, await check.PingSamples.CountAsync(x => x.DeviceId == device.Id, token));
        Assert.IsNull((await check.PingTargets.SingleAsync(x => x.DeviceId == device.Id && x.Target == lease.Target, token)).LeaseUntil);
        PingRollup bucket = await check.PingRollups.SingleAsync(x => x.DeviceId == device.Id, token);
        Assert.AreEqual(2L, bucket.Attempts);
        Assert.AreEqual(2L, bucket.Successes);
        Assert.AreEqual(40d, bucket.LatencySum);
        Assert.IsTrue(await check.PingSamples.Where(x => x.DeviceId == device.Id).AllAsync(x => x.Aggregated, token));
    }, snapshotReads);

    private sealed class BackfillBeforeSave(PingRollupBackfill backfill) : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (++Attempts == 1)
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, await backfill.RunBatchAsync(timeout.Token));
            }
            return result;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RollupWriteDoesNotWaitForAnUnrelatedDevice(bool legacyTarget) => WithReusableDatabase(async (resources, network, token) =>
    {
        (Device blocked, Device measured) = await SeedAsync(resources, token);
        DateTimeOffset start = PingRollupWriter.WindowStart(DateTimeOffset.UtcNow);
        string? target = legacyTarget ? null : measured.Address;
        await using NetworkDbContext blocker = network.CreateDbContext();
        PingRollup unrelated = new(blocked.Id, blocked.Address, "central", start);
        PingRollup measuredBucket = new(measured.Id, target, "central", start);
        blocker.PingRollups.AddRange(unrelated, measuredBucket);
        await blocker.SaveChangesAsync(token);

        await using (IDbContextTransaction held = await blocker.Database.BeginTransactionAsync(token))
        {
            await blocker.Database.ExecuteSqlAsync($"""
                SELECT [RowId] FROM [network].[PingRollups] WITH (XLOCK, ROWLOCK, INDEX(PK_PingRollups)) WHERE [RowId] = {unrelated.RowId}
                """, token);
            await using NetworkDbContext writer = network.CreateDbContext();
            await using IDbContextTransaction write = await writer.Database.BeginTransactionAsync(token);
            await writer.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1500", token);
            PingSample sample = target is null ? new(measured.Id, "central", start, start, true, 5) :
                new(measured.Id, target, measured.Address, "central", 1, start, start, PingOutcome.Success, 5);
            writer.PingSamples.Add(sample);
            await PingRollupWriter.AddAsync(writer, sample, backfill: true, token);
            await writer.SaveChangesAsync(token);
            await write.CommitAsync(token);
        }

        await using NetworkDbContext check = network.CreateDbContext();
        PingRollup saved = await check.PingRollups.SingleAsync(bucket => bucket.DeviceId == measured.Id, token);
        Assert.AreEqual(target, saved.Target);
        Assert.AreEqual(1L, saved.Attempts);
        Assert.AreEqual(5d, saved.LatencySum);
        Assert.IsTrue((await check.PingSamples.SingleAsync(token)).Aggregated);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Commit_RetriesDeadlockWithoutDuplicatingSample(bool disableTarget) => WithDatabase(async (resources, network, token) =>
    {
        TestClock clock = new();
        (Device device, Device _) = await SeedAsync(resources, token);
        PingSettings settings = new(network, clock, new OperationAuditWriter());
        await settings.EnsureAsync(token);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        PingStore original = new(network, new TestDevicePingSource(resources), clock);
        await original.ReconcileAsync(policy, token); await DueAsync(network, token);
        PingLease lease = (await original.ClaimAsync(policy, token)).Single(x => x.DeviceId == device.Id);
        await using NetworkDbContext db = network.CreateDbContext();
        string connectionString = db.Database.GetConnectionString()!;
        await using SqlConnection other = new(connectionString);
        await other.OpenAsync(token);
        await using SqlTransaction otherTransaction = (SqlTransaction)await other.BeginTransactionAsync(token);
        await using (SqlCommand hold = other.CreateCommand())
        {
            hold.Transaction = otherTransaction;
            hold.CommandText = "SELECT COUNT(*) FROM [network].[PingRollups] WITH (TABLOCKX, HOLDLOCK)";
            await hold.ExecuteScalarAsync(token);
        }
        PauseFirstRollup gate = new();
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(connectionString).AddInterceptors(gate).Options;
        PingStore tested = new(new PooledDbContextFactory<NetworkDbContext>(options), new TestDevicePingSource(resources), clock);
        using CancellationTokenSource workers = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool> commit = tested.CommitAsync(lease, policy, new(PingOutcome.Success, "127.0.0.1", 5), clock.Now, "central", workers.Token);
        Task? competitor = null;
        Exception? failure = null;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            competitor = Task.Run(async () =>
            {
                await using SqlCommand update = other.CreateCommand();
                update.Transaction = otherTransaction;
                update.CommandText = disableTarget
                    ? "UPDATE [network].[PingTargets] SET [Enabled] = 0 WHERE [DeviceId] = @device AND [Target] = @target"
                    : "UPDATE [network].[PingTargets] SET [DueAt] = [DueAt] WHERE [DeviceId] = @device AND [Target] = @target";
                update.Parameters.AddWithValue("@device", lease.DeviceId);
                update.Parameters.AddWithValue("@target", lease.Target);
                await update.ExecuteNonQueryAsync(workers.Token);
                await otherTransaction.CommitAsync(workers.Token);
            }, workers.Token);
            gate.Release.TrySetResult();
            Assert.AreEqual(!disableTarget, await commit.WaitAsync(TimeSpan.FromSeconds(40), token));
            await competitor;
            Assert.AreEqual(disableTarget ? 1 : 2, gate.Attempts);
            await using NetworkDbContext check = network.CreateDbContext();
            Assert.AreEqual(disableTarget ? 0 : 1, await check.PingSamples.CountAsync(x => x.DeviceId == device.Id, token));
            PingRollup? bucket = await check.PingRollups.SingleOrDefaultAsync(x => x.DeviceId == device.Id, token);
            if (disableTarget) Assert.IsNull(bucket);
            else
            {
                Assert.IsNotNull(bucket);
                Assert.AreEqual(1L, bucket.Attempts);
                Assert.AreEqual(5d, bucket.LatencySum);
                Assert.IsNull((await check.PingTargets.SingleAsync(x => x.DeviceId == device.Id && x.Target == lease.Target, token)).LeaseUntil);
            }
        }
        catch (Exception ex) { failure = ex; throw; }
        finally
        {
            await workers.CancelAsync();
            gate.Release.TrySetResult();
            try { await commit; } catch when (failure is not null) { }
            if (competitor is not null) { try { await competitor; } catch when (failure is not null) { } }
        }
    });

    private sealed class PauseFirstRollup : DbCommandInterceptor
    {
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [network].[PingRollups]", StringComparison.Ordinal) &&
                command.CommandText.Contains("WITH (UPDLOCK,", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    command.CommandText = "SET DEADLOCK_PRIORITY LOW; " + command.CommandText;
                    Entered.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                }
            }
            return result;
        }
    }

    [TestMethod]
    public Task RollupMigration_RejectsDataLosingDowngrade() => WithDatabase(async (resources, network, token) =>
    {
        (Device device, Device _) = await SeedAsync(resources, token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            db.PingSamples.Add(new PingSample(device.Id, "central", now, now, true, 5));
            await db.SaveChangesAsync(token);
        }
        Assert.AreEqual(1, await new PingRollupBackfill(network).RunBatchAsync(token));
        await using NetworkDbContext check = network.CreateDbContext();
        SqlException error = await Assert.ThrowsAsync<SqlException>(() => check.GetService<IMigrator>().MigrateAsync("20261109141451_SpeedRetention", token));
        Assert.AreEqual(51000, error.Number);
        Assert.AreEqual(1, await check.PingSamples.CountAsync(token));
        Assert.AreEqual(1, await check.PingRollups.CountAsync(token));
    });

    [TestMethod]
    public Task PingHistory_PagesByTimeAndKeepsTargetsAndLocationsSeparate() => WithReusableDatabase(async (resources, network, token) =>
    {
        (Device device, Device other) = await SeedAsync(resources, token);
        DateTimeOffset start = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        await using (NetworkDbContext db = network.CreateDbContext())
        {
            for (int i = 0; i < 60; i++)
                db.PingSamples.Add(new PingSample(device.Id, "router", null, "central", i + 1, start, start, PingOutcome.Success, i));
            db.PingSamples.Add(new PingSample(device.Id, "other-target", null, "central", 1, start, start, PingOutcome.Success, 100));
            db.PingSamples.Add(new PingSample(device.Id, "router", null, "other-location", 1000, start, start, PingOutcome.Success, 100));
            db.PingSamples.Add(new PingSample(other.Id, "router", null, "central", 1, start, start, PingOutcome.Success, 100));
            await db.SaveChangesAsync(token);
        }
        PingHistoryReader reader = new(network);
        PingHistoryQuery query = new(device.Id, start, start.AddMinutes(5), "router", "central", 1, false);
        PingHistoryPage first = await reader.QueryAsync(query, token);
        PingHistoryPage second = await reader.QueryAsync(query with { Page = 2 }, token);
        Assert.AreEqual(60L, first.Total);
        Assert.AreEqual(start, second.LastObservedAt);
        PingHistoryPage empty = await reader.QueryAsync(query with { Target = "absent" }, token);
        Assert.AreEqual(0L, empty.Total);
        Assert.IsFalse(empty.RollupsPending);
        Assert.IsNull(empty.LastObservedAt);
        Assert.HasCount(50, first.Items); Assert.HasCount(10, second.Items);
        Assert.AreEqual(0d, first.Items[0].LatencyMilliseconds);
        Assert.AreEqual(50d, second.Items[0].LatencyMilliseconds);
        PingHistoryPage reverse = await reader.QueryAsync(query with { Descending = true }, token);
        Assert.AreEqual(59d, reverse.Items[0].LatencyMilliseconds);
        Assert.IsTrue(first.RollupsPending);
        Assert.IsFalse(PingHistoryReader.Valid(query with { To = start.AddDays(8) }));
        Assert.IsFalse(PingHistoryReader.Valid(query with { From = start.AddMinutes(1) }));
    });

    private Task WithOptionalSnapshotDatabase(Func<Factory<ResourcesDbContext>, Factory<NetworkDbContext>, CancellationToken, Task> test, bool snapshotReads) =>
        WithReusableDatabase(test, snapshotReads);

    private Task WithReusableDatabase(Func<Factory<ResourcesDbContext>, Factory<NetworkDbContext>, CancellationToken, Task> test, bool snapshotReads = false)
    {
        return snapshotReads
            ? ReusableNetworkDatabase.ExecuteSnapshotAsync(RunAsync, TestContext.CancellationToken)
            : ReusableNetworkDatabase.ExecuteAsync(RunAsync, TestContext.CancellationToken);

        async Task RunAsync(SqlTestDatabase database, CancellationToken token)
        {
            Factory<ResourcesDbContext> resources = new(() => new ResourcesDbContext(new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options));
            Factory<NetworkDbContext> network = new(() => new NetworkDbContext(new DbContextOptionsBuilder<NetworkDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options));
            await test(resources, network, token);
        }
    }

    private Task WithDatabase(Func<Factory<ResourcesDbContext>, Factory<NetworkDbContext>, CancellationToken, Task> test, bool snapshotReads = false) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            Factory<ResourcesDbContext> resources = new(() => new ResourcesDbContext(new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options));
            Factory<NetworkDbContext> network = new(() => new NetworkDbContext(new DbContextOptionsBuilder<NetworkDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options));
            if (snapshotReads)
            {
                SqlConnectionStringBuilder? server = new(database.ConnectionString);
                string name = server.InitialCatalog;
                server.InitialCatalog = "master";
                server.Pooling = false;
                await using SqlConnection connection = new(server.ConnectionString);
                await connection.OpenAsync(token);
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = $"ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT ON";
                await command.ExecuteNonQueryAsync(token);
            }
            await using (ResourcesDbContext db = resources.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (NetworkDbContext db = network.CreateDbContext()) await db.Database.MigrateAsync(token);
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operations)) await db.Database.MigrateAsync(token);
            await test(resources, network, token);
        }, TestContext.CancellationToken);

    private static async Task<(Device Device, Device Other)> SeedAsync(Factory<ResourcesDbContext> resources, CancellationToken token)
    {
        await using ResourcesDbContext db = resources.CreateDbContext();
        Device device = new("Router", "127.0.0.1", false, DateTimeOffset.UtcNow);
        Device other = new("Server", "127.0.0.2", true, DateTimeOffset.UtcNow);
        db.Devices.AddRange(device, other); db.DeviceTargets.Add(new DeviceTarget(other.Id, "::1"));
        await db.SaveChangesAsync(token);
        return (device, other);
    }
    private static async Task DueAsync(Factory<NetworkDbContext> contexts, CancellationToken token)
    {
        await using NetworkDbContext db = contexts.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE network.PingTargets SET DueAt = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))", token);
    }
    private sealed class Factory<T>(Func<T> create) : IDbContextFactory<T> where T : DbContext { public T CreateDbContext() => create(); }
    private sealed class FailingAuditWriter : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated audit failure.");
    }
    private sealed class TestClock : TimeProvider { public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class CountingProbe : IPingProbe
    {
        private int calls;
        public int Calls => calls;
        public Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new PingMeasurement(PingOutcome.Success, target, 1));
        }
    }
    private sealed class SlowFirstProbe : IPingProbe
    {
        private int calls;
        public int Calls => calls;
        public TaskCompletionSource NinthStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token)
        {
            int index = Interlocked.Increment(ref calls);
            if (index == 1) await Release.Task.WaitAsync(token);
            if (index == 9) NinthStarted.TrySetResult();
            return new(PingOutcome.Success, target, 1);
        }
    }
}
