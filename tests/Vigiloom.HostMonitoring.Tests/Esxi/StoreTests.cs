using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Esxi;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class StoreTests(TestContext context)
{
    [TestMethod, TestCategory("Integration"), TestCategory("Database")]
    public Task FencesExpiredWritersAndRetainsOnlyCurrentGuestsAndOneDayOfMetrics() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            Guid id = Guid.CreateVersion7();
            EsxiStore store = new(factory, TimeProvider.System);
            Guid?[] claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.ClaimAsync(id, token)));
            Guid lease = claims.OfType<Guid>().Single();
            DateTimeOffset at = DateTimeOffset.UtcNow.AddMinutes(-1);
            EsxiInventory inventory = new("node", null, null, null, null, null, null, null, [], [], [], [], false);
            VirtualMachine guest = new(Guid.CreateVersion7(), "guest", VmPower.Running);
            HostSnapshot snapshot = new(inventory, new(at, 30, 40000, [new("vmnic0", 128, 64)]), [guest]);
            EsxiDiagnostics logs = new(EsxiStatus.Connected, [new("hostd", ["entry"])]);
            Assert.IsTrue(await store.SaveAsync(id, lease, EsxiStatus.Connected, snapshot, logs, token));
            Assert.IsFalse(await store.SaveAsync(id, lease, EsxiStatus.Connected, snapshot, logs, token));
            Assert.IsNull((await store.ReadAsync(id, false, false, token))!.Machines);
            EsxiOverview initial = (await store.ReadAsync(id, true, true, token))!;
            Assert.AreEqual(guest, initial.Machines!.Single());
            Assert.AreEqual("entry", initial.Diagnostics!.Logs.Single().Lines.Single());
            Assert.IsTrue(initial.Stale(at.AddMinutes(4)));

            async Task<Guid> NextAsync()
            {
                await db.EsxiStates.Where(row => row.DeviceId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.DueAt, at.AddMinutes(-2)), token);
                return (await store.ClaimAsync(id, token))!.Value;
            }
            Guid replaced = await NextAsync();
            Guid current = await NextAsync();
            Assert.IsFalse(await store.SaveAsync(id, replaced, EsxiStatus.Timeout, null, null, token));
            Assert.IsTrue(await store.SaveAsync(id, current, EsxiStatus.Timeout, null, null, token));
            EsxiOverview failure = (await store.ReadAsync(id, true, false, token))!;
            Assert.IsTrue(failure.Stale(DateTimeOffset.UtcNow));
            Assert.AreEqual(guest, failure.Machines!.Single());
            HostSnapshot empty = snapshot with { Sample = snapshot.Sample with { Time = at.AddSeconds(20) }, Machines = [] };
            Assert.IsTrue(await store.SaveAsync(id, await NextAsync(), EsxiStatus.Connected, empty, logs, token));
            Assert.IsEmpty((await store.ReadAsync(id, true, true, token))!.Machines!);
            db.EsxiReadings.Add(new() { DeviceId = id, OccurredAt = at.AddDays(-1) });
            await db.SaveChangesAsync(token);
            EsxiSample[] series = await store.PerformanceAsync(id, at.AddDays(-2), at.AddMinutes(1), token);
            Assert.HasCount(2, series);
            Assert.AreEqual(128d, series[0].Traffic.Single().ReceivedBytesPerSecond);
            await EsxiStore.RetainAsync(db, token);
            Assert.AreEqual(2, await db.EsxiReadings.CountAsync(token));
            Guid late = await NextAsync();
            await HostDeviceDeletion.ExecuteAsync(db, new(id, []), token);
            Assert.IsFalse(await store.SaveAsync(id, late, EsxiStatus.Connected, empty, logs, token));
            Assert.IsNull(await store.ClaimAsync(id, token));
            Assert.IsNull(await store.ReadAsync(id, true, true, token));
            Assert.IsFalse(await db.EsxiReadings.AnyAsync(token));
        }, context.CancellationToken);
}
