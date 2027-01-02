using System.IO.Compression;
using System.Data.Common;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.Diagnostics;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DiagnosticStoreTests(TestContext context)
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vigiloom-packages-");
    private readonly RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
    private readonly TestClock clock = new();
    private readonly Audit audit = new();
    private WatchdogManagement management = null!;

    private sealed class Audit : IOperationAuditWriter<OperationAudit>
    {
        internal List<OperationAudit> Events { get; } = [];
        internal bool Fail { get; set; }

        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit entry, CancellationToken token)
        {
            Assert.AreSame(connection, transaction.Connection);
            _ = OperationAuditValidation.Encode(entry);
            if (Fail) throw new IOException();
            Events.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    private Task RunAsync(Func<HostMonitoringDbContext, DiagnosticStore, DiagnosticVolume, CancellationToken, Task> test,
        int capacity = 1000000) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            ConfigurationManager config = new();
            config["Vigiloom:Diagnostics:Path"] = root.FullName;
            config["Vigiloom:Diagnostics:CapacityBytes"] = capacity.ToString(System.Globalization.CultureInfo.InvariantCulture);
            DiagnosticVolume volume = new(config, factory, clock);
            management = new(factory, audit, volume, clock);
            await test(db, new(factory, clock, volume), volume, token);
        }, context.CancellationToken);

    private ServiceSample Sample => new(clock.Now, AgentCondition.Failed, 0, 1, false, 3, true, false, null);

    private DiagnosticIncident Incident(char key) => new(Guid.CreateVersion7(), clock.Now, clock.Now, AgentCondition.Failed,
        new string(key, 64), 1, false, true);

    private WatchdogReport Report(RegisteredAgentIdentity owner, params DiagnosticIncident[] incidents) =>
        new(owner.DeviceId, "1.0.0", Sample, incidents.Select(i => new PendingIncident(i, 500)).ToArray());

    private byte[] Package(DiagnosticIncident i)
    {
        using MemoryStream stream = new();
        using (GZipStream gzip = new(stream, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(gzip, new DiagnosticSnapshot(i.Id, i.FirstAt, [Sample], []));
        return stream.ToArray();
    }

    [TestMethod]
    public Task CommandsRequireFreshObservationAndCommittedAuditAndTrackAcknowledgements() => RunAsync(async (db, store, volume, token) =>
    {
        Guid actor = Guid.CreateVersion7();
        Guid device = identity.DeviceId;
        Guid agent = identity.AgentId;
        Assert.IsFalse(await management.RequestAsync(device, agent, actor, null, true, token));
        await store.ReceiveAsync(identity, Report(identity), token);
        audit.Fail = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => management.RequestAsync(device, agent, actor, null, true, token));
        Assert.IsNull((await management.GetAsync(device, agent, 1, token))!.CommandId);
        audit.Fail = false;
        Assert.IsTrue(await management.RequestAsync(device, agent, actor, null, false, token));
        WatchdogCommand? command = (await store.ReceiveAsync(identity, Report(identity), token))!.Command;
        Assert.IsNotNull(command);
        Assert.IsFalse(command.Restart);
        Assert.IsFalse(await management.RequestAsync(device, agent, actor, command.Id, true, token));
        DiagnosticIncident manual = Incident('B') with { Id = command.Id, Manual = true };
        WatchdogResponse? response = await store.ReceiveAsync(identity,
            Report(identity, manual) with { Result = new(command.Id, true) }, token);
        Assert.IsNotNull(response);
        Assert.IsNull(response.Command);
        Assert.AreEqual(command.Id, response.Upload);
        Assert.IsTrue(await volume.PublishAsync(identity, command.Id, Package(manual), token));
        Assert.IsNull(await management.DownloadAsync(Guid.CreateVersion7(), agent, actor, command.Id, token));
        Assert.IsNotNull(await management.DownloadAsync(device, agent, actor, command.Id, token));
        Assert.IsTrue(await management.RequestAsync(device, agent, actor, command.Id, true, token));
        Assert.IsFalse(await management.RequestAsync(device, agent, actor, command.Id, true, token));
        Assert.HasCount(3, audit.Events);
        Assert.IsTrue(audit.Events.All(e => e.ActorId == actor && e.ResourceId == device));
        clock.Now = clock.Now.AddMinutes(11);
        Assert.IsNull((await store.ReceiveAsync(identity, Report(identity), token))!.Command);
    });

    [TestMethod]
    public Task ConcurrentUploadsEnforceDeviceLimitAndReplayDoesNotDoubleCount() => RunAsync(async (db, store, volume, token) =>
    {
        DiagnosticIncident[] incidents = "ABCD".Select(Incident).ToArray();
        WatchdogReport report = Report(identity, incidents);
        Assert.IsNotNull(await store.ReceiveAsync(identity, report, token));
        await Task.WhenAll(incidents.Select(i => volume.PublishAsync(identity, i.Id, Package(i), token)));
        WatchdogResponse? replay = await store.ReceiveAsync(identity, report, token);
        Assert.IsNotNull(replay);
        Assert.HasCount(4, replay.Acknowledged);
        Assert.IsNull(replay.Upload);
        Assert.AreEqual(3, await db.Incidents.CountAsync(i => i.StoredAt != null, token));
        Assert.HasCount(3, root.GetFiles());
        Assert.IsFalse(await db.AgentStatuses.AnyAsync(token));
        await store.ReceiveAsync(identity, Report(identity, incidents[0] with { Occurrences = 10 }), token);
        await store.ReceiveAsync(identity, report, token);
        Assert.AreEqual(13, await db.Incidents.SumAsync(i => i.Occurrences, token));
        IMigrator migrator = db.GetService<IMigrator>();
        SqlException error = await Assert.ThrowsExactlyAsync<SqlException>(() =>
            migrator.MigrateAsync("20270101172538_HeartbeatChanges", token));
        Assert.AreEqual(51001, error.Number);
        Assert.AreEqual(4, await db.Incidents.CountAsync(token));
        clock.Now = clock.Now.AddDays(14);
        await volume.CleanupAsync(token);
        Assert.IsFalse(await db.Incidents.AnyAsync(token));
        Assert.IsEmpty(root.GetFiles());
        await migrator.MigrateAsync("20270101172538_HeartbeatChanges", token);
    });

    [TestMethod]
    public Task ConcurrentReplicasKeepOneRepresentativeAndFenceDeletedDevice() => RunAsync(async (db, store, volume, token) =>
    {
        RegisteredAgentIdentity second = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
        DiagnosticIncident a = Incident('A');
        DiagnosticIncident b = Incident('A');
        await store.ReceiveAsync(identity, Report(identity, a), token);
        await store.ReceiveAsync(second, Report(second, b), token);
        Assert.IsFalse(await volume.PublishAsync(second, a.Id, Package(a), token));
        Assert.IsFalse(await volume.PublishAsync(identity, a.Id, [1, 2, 3], token));
        Assert.IsFalse(await volume.PublishAsync(identity, a.Id, Package(b), token));
        await Task.WhenAll(volume.PublishAsync(identity, a.Id, Package(a), token),
            volume.PublishAsync(second, b.Id, Package(b), token));
        Assert.AreEqual(1, await db.Incidents.CountAsync(i => i.StoredAt != null, token));
        WatchdogView? view = await management.GetAsync(identity.DeviceId, identity.AgentId, 1, token);
        Assert.IsNotNull(view);
        Assert.AreEqual(2, view.History.Single().AffectedDevices);
        Assert.HasCount(1, root.GetFiles());
        foreach (RegisteredAgentIdentity owner in new[] { identity, second })
        {
            await HostDeviceDeletion.ExecuteAsync(db, new(owner.DeviceId, [owner.AgentId]), token);
            Assert.IsNull(await store.ReceiveAsync(owner, Report(owner, Incident('B')), token));
        }
        await volume.CleanupAsync(token);
        Assert.IsEmpty(root.GetFiles());
        Assert.IsFalse(await db.Watchdogs.AnyAsync(token));
    });

    [TestMethod]
    public Task SupersededCollectionCannotBlockNewCommandsOrAutomaticEvidence() => RunAsync(async (db, store, volume, token) =>
    {
        Guid actor = Guid.CreateVersion7();
        await store.ReceiveAsync(identity, Report(identity), token);
        Assert.IsTrue(await management.RequestAsync(identity.DeviceId, identity.AgentId, actor, null, false, token));
        Guid previous = (await store.ReceiveAsync(identity, Report(identity), token))!.Command!.Id;
        DiagnosticIncident old = Incident('A') with { Id = previous, Manual = true };
        clock.Now = clock.Now.AddMinutes(11);
        await store.ReceiveAsync(identity, Report(identity), token);
        Assert.IsTrue(await management.RequestAsync(identity.DeviceId, identity.AgentId, actor, previous, true, token));
        DiagnosticIncident fault = Incident('B');
        WatchdogResponse? receipt = await store.ReceiveAsync(identity, Report(identity, old, fault) with
            { Result = new(previous, true) }, token);
        Assert.IsNotNull(receipt);
        Assert.IsTrue(receipt.Command?.Restart);
        Assert.AreEqual(previous, receipt.Acknowledged.Single());
        Assert.AreEqual(fault.Id, receipt.Upload);
        Assert.AreEqual(fault.Id, (await db.Incidents.SingleAsync(token)).Id);
        Assert.IsFalse(await volume.PublishAsync(identity, old.Id, Package(old), token));
    });

    [TestMethod]
    public Task UnresponsiveRequiresBothLocalAndRemoteHeartbeatLoss() => RunAsync(async (db, store, volume, token) =>
    {
        DateTimeOffset start = clock.Now.AddMinutes(-6);
        AgentPulse pulse = new(42, "1.0", start, start, 30, start, start, "Accepted", null, null, null, null, null, false);
        WatchdogReport Stale() => Report(identity) with
            { Sample = Sample with { Condition = AgentCondition.Unknown, ProcessId = 42, Pulse = pulse } };
        Assert.IsFalse((await store.ReceiveAsync(identity, Stale(), token))!.Unresponsive);
        Domain.HostAgentStatus status = new(identity.AgentId, identity.DeviceId, 1, start);
        status.RecordHeartbeat(start);
        db.AgentStatuses.Add(status);
        await db.SaveChangesAsync(token);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.IsTrue((await store.ReceiveAsync(identity, Stale(), token))!.Unresponsive);
        Assert.AreEqual(AgentCondition.Unresponsive, (await management.GetAsync(identity.DeviceId, identity.AgentId, 1, token))!.Sample.Condition);
        clock.Now = clock.Now.AddMinutes(1);
        status.RecordHeartbeat(clock.Now);
        await db.SaveChangesAsync(token);
        Assert.IsFalse((await store.ReceiveAsync(identity, Stale(), token))!.Unresponsive);
        Assert.AreEqual(AgentCondition.Unknown, (await management.GetAsync(identity.DeviceId, identity.AgentId, 1, token))!.Sample.Condition);
    });

    [TestMethod]
    public Task FullVolumeRetainsOnlySummaryAndRejectsForgedManualCollection() => RunAsync(async (db, store, volume, token) =>
    {
        DiagnosticIncident a = Incident('A');
        Assert.IsNull(await store.ReceiveAsync(identity, Report(identity, a with { Manual = true }), token));
        Assert.IsNull(await store.ReceiveAsync(identity, Report(identity, a, a), token));
        WatchdogResponse? response = await store.ReceiveAsync(identity, Report(identity, a), token);
        Assert.IsNotNull(response);
        Assert.IsNull(response.Upload);
        Assert.IsTrue((await db.Incidents.SingleAsync(token)).SummaryOnly);
        Assert.IsEmpty(root.GetFiles());
    }, 1);
}
