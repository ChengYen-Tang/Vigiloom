using System.IO.Compression;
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
