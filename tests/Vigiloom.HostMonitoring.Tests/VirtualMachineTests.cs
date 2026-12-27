using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class VirtualMachineTests(TestContext context)
{
    [TestMethod]
    public void RejectsAmbiguousSnapshots()
    {
        VirtualMachine vm = new(Guid.CreateVersion7(), "web", VmPower.Running);
        VmBatch batch = new(VmBatch.Version, Guid.CreateVersion7(), DateTimeOffset.UtcNow, Hypervisor.Kvm, VmCollection.Complete, [vm]);
        Assert.IsTrue(VmBatch.TryRead(batch.Encode(), out VmBatch? decoded));
        Assert.AreEqual(vm, decoded.Items.Single());
        Assert.Throws<ArgumentException>(() => (batch with { Items = [vm, vm] }).Encode());
        Assert.Throws<ArgumentException>(() => (batch with { Status = VmCollection.Failed }).Encode());
        Assert.Throws<ArgumentException>(() => (batch with { Items = [vm with { CpuPercent = double.NaN }] }).Encode());
        Assert.IsFalse(VmBatch.TryRead("{}"u8, out _));
    }

    [TestMethod, TestCategory("Integration"), TestCategory("Database")]
    public Task StoresAtomicSnapshotsAndScopesHistoryToCurrentRegistration() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            await HostMonitoringDataMigration.InitializeFreshAsync(factory, token);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow.AddSeconds(-10);
            HostObservationReceiver receiver = new(factory, TimeProvider.System);
            HostAgentMonitoring monitoring = new(factory, TimeProvider.System);
            DeviceAgentState device = new(identity.DeviceId, 1, true);
            AgentRegistrationSummary registration = new(identity.AgentId, 1, now.AddDays(-1), null);
            VirtualMachine vm = new(Guid.CreateVersion7(), "guest", VmPower.Running, CpuPercent: 20);
            VmBatch current = new(VmBatch.Version, Guid.CreateVersion7(), now, Hypervisor.HyperV, VmCollection.Complete, [vm]);
            Task<BatchReceiptStatus> Send(VmBatch batch) => receiver.ReceiveAsync(identity, batch.Encode(), token);
            Assert.IsFalse((await monitoring.GetAsync(device, registration, token)).HasVirtualization);
            BatchReceiptStatus[] outcomes = await Task.WhenAll(Send(current), Send(current));
            Assert.Contains(BatchReceiptStatus.Accepted, outcomes);
            Assert.Contains(BatchReceiptStatus.AlreadyAccepted, outcomes);
            Assert.AreEqual(BatchReceiptStatus.Conflict, await Send(current with { Items = [] }));
            Assert.AreEqual(BatchReceiptStatus.Accepted, await Send(current with
                { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddMinutes(-1), Items = [vm with { Name = "prior" }] }));
            Assert.IsTrue((await monitoring.GetAsync(device, registration, token)).HasVirtualization);
            VmOverview? view = await monitoring.ReadMachinesAsync(device, registration, vm.Id, 1, token);
            Assert.IsNotNull(view);
            Assert.AreEqual(vm, view.Snapshot.Items.Single());
            Assert.HasCount(2, view.History);
            Assert.AreEqual(20d, view.History[0].CpuPercent);
            Assert.IsNull(await monitoring.ReadMachinesAsync(device with { Generation = 2 }, registration, vm.Id, 1, token));
            Assert.IsNull(await monitoring.ReadMachinesAsync(device, registration with { RevokedAt = now }, vm.Id, 1, token));
            await db.VmSamples.Where(x => x.At < now).ExecuteUpdateAsync(s => s.SetProperty(x => x.At, now.AddDays(-2)), token);
            await HostMetricRetentionCore.RunBatchAsync(db, token);
            Assert.AreEqual(1, await db.VmSamples.CountAsync(token));
            Assert.AreEqual(BatchReceiptStatus.Accepted, await Send(current with
                { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddSeconds(1), Items = [], Provider = Hypervisor.None }));
            Assert.IsFalse((await monitoring.GetAsync(device, registration, token)).HasVirtualization);
            await HostDeviceDeletion.ExecuteAsync(db, new(identity.DeviceId, [identity.AgentId]), token);
            Assert.IsFalse(await db.VmSamples.AnyAsync(token));
            Assert.IsFalse(await db.VmInventories.AnyAsync(token));
        }, context.CancellationToken);
}
