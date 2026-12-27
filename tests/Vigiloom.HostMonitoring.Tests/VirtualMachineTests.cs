using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Application;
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
    public Task StoresAtomicSnapshotsAndScopesReadsToCurrentRegistration() =>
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
            VmOverview? view = await monitoring.ReadMachinesAsync(device, registration, token);
            Assert.IsNotNull(view);
            Assert.AreEqual(vm, view.Snapshot.Items.Single());
            Assert.AreEqual(1, await db.VmInventories.CountAsync(token));
            Assert.IsNull(await monitoring.ReadMachinesAsync(device with { Generation = 2 }, registration, token));
            Assert.IsNull(await monitoring.ReadMachinesAsync(device, registration with { RevokedAt = now }, token));
            // A live migration can briefly report the same guest from both hosts.
            RegisteredAgentIdentity other = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DeviceAgentState destination = new(other.DeviceId, 1, true);
            AgentRegistrationSummary second = new(other.AgentId, 1, now, null);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(other,
                (current with { BatchId = Guid.CreateVersion7() }).Encode(), token));
            Assert.AreEqual(BatchReceiptStatus.Accepted, await Send(current with
                { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddSeconds(1), Items = [] }));
            Assert.AreEqual(BatchReceiptStatus.Accepted, await Send(current with { BatchId = Guid.CreateVersion7() }));
            Assert.IsEmpty((await monitoring.ReadMachinesAsync(device, registration, token))!.Snapshot.Items);
            Assert.AreEqual(vm.Id, (await monitoring.ReadMachinesAsync(destination, second, token))!.Snapshot.Items.Single().Id);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await Send(current with
                { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddSeconds(2), Items = [], Provider = Hypervisor.None }));
            Assert.IsFalse((await monitoring.GetAsync(device, registration, token)).HasVirtualization);
            await HostDeviceDeletion.ExecuteAsync(db, new(identity.DeviceId, [identity.AgentId]), token);
            Assert.AreEqual(other.AgentId, await db.VmInventories.Select(x => x.AgentId).SingleAsync(token));
        }, context.CancellationToken);
}
