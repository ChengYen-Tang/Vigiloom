using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InventoryPublicationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public Task WindowsRelationships_DowngradeProtectsSnapshotsHistoryAndWindowsUpdateSources(int kind) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int fence = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, fence);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid id = Guid.Parse("11111111-1111-4111-8111-111111111111");
            InventoryEntry item = new($"{id:D}:1", "update", UpdateId: id, UpdateRevision: 1, UpdateInstalled: true,
                UpdateRebootRequired: false, UpdateCves: [], UpdateKbs: [], UpdateServerSelection: 0, UpdateSupersededIds: []);
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([item]);
            InventoryChunk chunk = new(InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, InventorySource.WindowsUpdate, now, InventoryOutcome.Partial, 0, 1, 1,
                measured.Bytes, InventoryDigest.Combine([measured.Digest]), [item]);
            InventorySnapshot snapshot = new(owner, chunk, now);
            if (kind == 0) db.InventorySnapshots.Add(snapshot);
            if (kind is 1 or 2)
            {
                // Even an empty relationship array is new-schema evidence that older readers cannot understand.
                const string json = "{\"UpdateSupersededIds\":[]}";
                db.InventoryChanges.Add(new InventoryChangeRecord(snapshot, now, kind == 1 ? 3 : 1, item.Key, kind == 1 ? json : null, kind == 2 ? json : null));
            }
            if (kind is 0 or 3) db.InventorySources.Add(new InventorySourceState(owner, InventorySource.WindowsUpdate));
            await db.SaveChangesAsync(token);
            IMigrator migrator = db.GetService<IMigrator>();
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[fence - 1], token));
        }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public Task WindowsUpdate_MigrationBlocksDowngradeForRetainedEvidence(int kind) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int fence = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, fence);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid id = Guid.Parse("11111111-1111-4111-8111-111111111111");
            InventoryEntry item = kind == 3 ? new InventoryEntry("host", "machine", "10", "X64", OperatingSystem: "Windows", ProcessArchitecture: "X64",
                Runtime: ".NET", AvailableProcessorCount: 2, OperatingSystemFamily: "Windows", WindowsEdition: "ServerStandard",
                WindowsBuild: 20348, WindowsRevision: 1, WindowsInstallationType: "Server Core") :
                new InventoryEntry($"{id:D}:1", "update", UpdateId: id, UpdateRevision: 1,
                    UpdateInstalled: true, UpdateRebootRequired: false, UpdateCves: ["CVE-2025-1234"], UpdateKbs: []);
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([item]);
            InventoryChunk chunk = new(InventoryChunkCodec.WindowsUpdateSchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, kind == 3 ? InventorySource.HostSystem : InventorySource.WindowsUpdate,
                now, kind == 3 ? InventoryOutcome.Complete : InventoryOutcome.Partial, 0, 1, 1,
                measured.Bytes, InventoryDigest.Combine([measured.Digest]), [item]);
            InventorySnapshot snapshot = new(owner, chunk, now);
            if (kind is 0 or 1) db.InventorySources.Add(new InventorySourceState(owner, InventorySource.WindowsUpdate));
            if (kind == 1) db.InventorySnapshots.Add(snapshot);
            if (kind is 2 or 3) db.InventoryChanges.Add(new InventoryChangeRecord(snapshot, now, 1, item.Key, null, System.Text.Json.JsonSerializer.Serialize(item)));
            await db.SaveChangesAsync(token);
            IMigrator migrator = db.GetService<IMigrator>();
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[fence - 1], token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task WindowsUpdate_PartialSnapshotPersistsWithoutCompleteCoverage() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid id = Guid.Parse("11111111-1111-4111-8111-111111111111");
            InventoryEntry item = new($"{id:D}:1", "update", UpdateId: id, UpdateRevision: 1,
                UpdateInstalled: false, UpdateRebootRequired: false, UpdateCves: ["CVE-2025-1234"], UpdateKbs: []);
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([item]);
            InventoryChunk chunk = new(InventoryChunkCodec.WindowsUpdateSchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, InventorySource.WindowsUpdate, now, InventoryOutcome.Partial, 0, 1, 1,
                measured.Bytes, InventoryDigest.Combine([measured.Digest]), [item]);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
            Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
            await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
            await transaction.CommitAsync(token);
            db.ChangeTracker.Clear();
            InventorySourceState state = await db.InventorySources.AsNoTracking().SingleAsync(x => x.AgentId == owner.AgentId, token);
            Assert.IsNull(state.CurrentGeneration);
            Assert.AreEqual(InventorySnapshotStatus.Partial, state.LastStatus);
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(x => x.AgentId == owner.AgentId, token));
            InventoryQuery query = new(new TestFactory(options));
            Assert.AreEqual(1, await query.GetPendingUpdatesAsync(owner.DeviceId, owner.AgentId, token));
            InventorySourceView updates = (await query.GetAsync(owner.DeviceId, owner.AgentId, token)).Sources.Single();
            Assert.AreEqual(chunk.SnapshotId, updates.PartialSnapshotId);
            Assert.IsNull(updates.CurrentSnapshotId);
            Assert.IsNull(await query.GetPendingUpdatesAsync(Guid.CreateVersion7(), owner.AgentId, token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task WindowsRelease_PublishesAndQueriesVersionChanges() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryEntry item = new("host", "machine", "10.0.20348", "X64", OperatingSystem: "Windows", ProcessArchitecture: "X64",
                Runtime: ".NET", AvailableProcessorCount: 2, OperatingSystemFamily: "Windows", WindowsEdition: "ServerStandard", WindowsBuild: 20348, WindowsRevision: 3000);
            Guid first = await Publish(1, item);
            Guid second = await Publish(2, item with { WindowsRevision = 3001 });
            InventoryQuery query = new(new TestFactory(options));
            DeviceInventoryView view = await query.GetAsync(owner.DeviceId, owner.AgentId, token);
            Assert.AreEqual(second, view.Sources.Single().CurrentSnapshotId);
            InventorySnapshotChunkView? payload = await query.GetChunkAsync(owner.DeviceId, owner.AgentId, InventorySource.HostSystem, second, 0, token);
            Assert.IsNotNull(payload);
            Assert.AreEqual(3001, payload.Items.Single().WindowsRevision);
            InventoryChangeRecord? change = await db.InventoryChanges.AsNoTracking().SingleAsync(token);
            Assert.Contains("3000", change.BeforeJson!);
            Assert.Contains("3001", change.AfterJson!);
            Assert.AreNotEqual(first, second);

            async Task<Guid> Publish(long generation, InventoryEntry entry)
            {
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([entry]);
                InventoryChunk chunk = new(InventoryChunkCodec.WindowsReleaseSchemaVersion, Guid.CreateVersion7(), now,
                    Guid.CreateVersion7(), generation, InventorySource.HostSystem, now, InventoryOutcome.Complete, 0, 1, 1,
                    measured.Bytes, InventoryDigest.Combine([measured.Digest]), [entry]);
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
                return chunk.SnapshotId;
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Migration_WindowsReleasePreventsDataLossOnDowngrade(bool historyOnly) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int fence = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, fence);
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[fence - 1], token);
            await migrator.MigrateAsync(null, token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryEntry item = new("host", "machine", "10.0.20348", "X64", OperatingSystem: "Windows", ProcessArchitecture: "X64",
                Runtime: ".NET", AvailableProcessorCount: 2, OperatingSystemFamily: "Windows", WindowsEdition: "ServerStandard", WindowsBuild: 20348, WindowsRevision: 3000);
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([item]);
            InventoryChunk chunk = new(InventoryChunkCodec.WindowsReleaseSchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, InventorySource.HostSystem, now, InventoryOutcome.Complete, 0, 1, 1,
                measured.Bytes, InventoryDigest.Combine([measured.Digest]), [item]);
            InventorySnapshot snapshot = new(owner, chunk, now);
            if (historyOnly)
                db.InventoryChanges.Add(new InventoryChangeRecord(snapshot, now, 1, item.Key, null, System.Text.Json.JsonSerializer.Serialize(item)));
            else
            {
                db.InventorySources.Add(new InventorySourceState(owner, chunk.Source));
                db.InventorySnapshots.Add(snapshot);
            }
            await db.SaveChangesAsync(token);
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[fence - 1], token));
        }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Migration_DpkgSourceSchemaPreventsDataLossOnDowngrade(bool historyOnly) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int fence = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, fence);
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[fence - 1], token);
            await migrator.MigrateAsync(null, token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryEntry item = new("foo", "foo", "1.0-1", "amd64", SourcePackageName: "foo-source", SourcePackageVersion: "1.0-1");
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([item]);
            InventoryChunk chunk = new(InventoryChunkCodec.DpkgSourceSchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 1,
                measured.Bytes, InventoryDigest.Combine([measured.Digest]), [item]);
            InventorySnapshot snapshot = new(owner, chunk, now);
            if (historyOnly)
                db.InventoryChanges.Add(new InventoryChangeRecord(snapshot, now, 1, item.Key, null, System.Text.Json.JsonSerializer.Serialize(item)));
            else
            {
                db.InventorySources.Add(new InventorySourceState(owner, chunk.Source));
                db.InventorySnapshots.Add(snapshot);
            }
            await db.SaveChangesAsync(token);
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[fence - 1], token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Runtime_PagesAcrossChunksAndMatchesListenerOwnerByPidAndStartTime() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            async Task Publish(InventorySource source, InventoryEntry[][] chunks, long generation = 1,
                InventoryOutcome outcome = InventoryOutcome.Complete)
            {
                Guid snapshot = Guid.CreateVersion7();
                (int Bytes, byte[] Digest)[] sizes = chunks.Select(items => InventoryDigest.MeasureChunk(items)).ToArray();
                byte[] digest = InventoryDigest.Combine(sizes.Select(size => size.Digest).ToArray());
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                for (int index = 0; index < chunks.Length; index++)
                {
                    int schema = source switch
                    {
                        InventorySource.HostProcesses => InventoryChunkCodec.ProcessUsageSchemaVersion,
                        InventorySource.LinuxAccounts => InventoryChunkCodec.SchemaVersion,
                        _ => InventoryChunkCodec.ProcessSchemaVersion
                    };
                    InventoryChunk chunk = new(schema, Guid.CreateVersion7(), now, snapshot,
                        generation, source, now, outcome, index, chunks.Length, chunks.Sum(items => items.Length),
                        sizes.Sum(size => size.Bytes), digest, chunks[index]);
                    InventoryStaging.Result staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
                    if (index == chunks.Length - 1)
                    {
                        Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                        await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
                    }
                }
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }

            await Publish(InventorySource.LinuxAccounts, [[new("alice", "alice", NumericId: 500, PrimaryGroupId: 10)]]);
            InventoryEntry[] firstPage = Enumerable.Range(1, RuntimePage.PageSize)
                .Select(id => new InventoryEntry($"p{id:D2}", "agent", NumericId: (uint)id, ProcessStartedAt: now.AddMinutes(-1))).ToArray();
            InventoryEntry worker = new("p42", "Worker", NumericId: 42, ProcessStartedAt: now, ParentProcessId: 1,
                RunAs: "uid:500", ExecutablePath: "/opt/worker", Usage: new(now, 4096, 120, 0, 50));
            await Publish(InventorySource.HostProcesses, [firstPage, [worker]]);
            await Publish(InventorySource.HostListeners, [[
                new("a", "tcp", Protocol: "tcp", Address: "::1", Port: 80, OwningProcessId: 42, OwningProcessStartedAt: now),
                new("b", "tcp", Protocol: "tcp", Address: "::1", Port: 80, OwningProcessId: 42, OwningProcessStartedAt: now.AddTicks(-1)),
                new("c", "udp", Protocol: "udp", Address: "::1", Port: 80, OwningProcessId: 42, OwningProcessStartedAt: now)]],
                outcome: InventoryOutcome.Partial);
            await Publish(InventorySource.HostServices, [[new("a", "web", ServiceStatus: "Active"),
                new("b", "worker", ServiceStatus: "Inactive"), new("c", "legacy", ServiceStatus: "ſtopped"),
                new("d", "pending", ServiceStatus: "StartPending")]]);

            RuntimeQuery query = new(new TestFactory(options));
            Task<RuntimePage> Read(InventorySource source, string? search = null, string? state = null, string? protocol = null,
                int? port = null, int page = 1, string? sort = null) => query.ReadAsync(owner.DeviceId, owner.AgentId, source, search, state, protocol, port, page, token, sort);
            Assert.AreEqual(21, (await Read(InventorySource.HostProcesses)).Total);
            RuntimePage second = await Read(InventorySource.HostProcesses, page: 2);
            RuntimeRow row = Assert.ContainsSingle(second.Items);
            Assert.AreEqual("Worker", row.Name);
            Assert.AreEqual("agent", row.ParentName);
            Assert.AreEqual(1, row.ParentProcessId);
            Assert.AreEqual("uid:500", row.RunAs);
            Assert.AreEqual("alice", row.AccountName);
            Assert.AreEqual("/opt/worker", row.ExecutablePath);
            Assert.AreEqual(worker.Usage, row.Usage);
            Assert.AreEqual(now, second.ListenersObservedAt);
            Assert.IsTrue(second.ListenersPartial);
            Assert.HasCount(2, row.Listeners!);
            foreach (string order in new[] { "cpu", "-cpu", "-pid", "-memory", "account", "-started", "-name" })
            {
                RuntimePage sorted = await Read(InventorySource.HostProcesses, sort: order);
                Assert.AreEqual(order, sorted.AppliedSort);
                Assert.AreEqual(21, sorted.Total);
                Assert.AreEqual("Worker", sorted.Items[0].Name);
                Assert.HasCount(2, sorted.Items[0].Listeners!);
            }
            Assert.AreEqual(20u, Assert.ContainsSingle((await Read(InventorySource.HostProcesses, page: 2, sort: "-cpu")).Items).Pid);
            RuntimePage endpoints = await Read(InventorySource.HostListeners, protocol: "tcp", sort: "-account");
            Assert.AreEqual(now, endpoints.ProcessesObservedAt);
            Assert.AreEqual(2, endpoints.Total);
            Assert.AreEqual("alice", endpoints.Items[0].AccountName);
            Assert.AreEqual("/opt/worker", endpoints.Items[0].ExecutablePath);
            Assert.AreEqual("agent", endpoints.Items[0].ParentName);
            Assert.AreEqual(42u, endpoints.Items[1].Pid);
            Assert.AreEqual("", endpoints.Items[1].Name);
            Assert.AreEqual(now.AddTicks(-1), endpoints.Items[1].StartedAt);
            Assert.IsNull(endpoints.Items[1].ExecutablePath);
            Assert.IsNull(endpoints.Items[1].RunAs);
            Assert.AreEqual("pending", (await Read(InventorySource.HostServices, state: "other", sort: "-name")).Items[0].Name);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => Read(InventorySource.HostServices, sort: "cpu"));
            Assert.AreEqual(1, (await Read(InventorySource.HostProcesses, "42")).Total);
            Assert.AreEqual("web", Assert.ContainsSingle((await Read(InventorySource.HostServices, state: "running")).Items).Name);
            Assert.AreEqual(2, (await Read(InventorySource.HostServices, state: "stopped")).Total);
            Assert.AreEqual("pending", Assert.ContainsSingle((await Read(InventorySource.HostServices, state: "other")).Items).Name);
            Assert.AreEqual(1, (await Read(InventorySource.HostListeners, "worker", protocol: "tcp", port: 80)).Total);
            Assert.AreEqual(0, (await Read(InventorySource.HostListeners, port: 8080)).Total);
            Assert.AreEqual(0, (await query.ReadAsync(Guid.CreateVersion7(), owner.AgentId, InventorySource.HostProcesses,
                null, null, null, null, 1, token)).Total);
            await Publish(InventorySource.HostProcesses, [firstPage, [worker with { Usage = new(now, 8192, 0) }]], 2);
            Assert.IsFalse(await db.InventoryChanges.AnyAsync(token));
            Assert.AreEqual(8192, Assert.ContainsSingle((await Read(InventorySource.HostProcesses, "42")).Items).Usage!.WorkingSetBytes);
            await Publish(InventorySource.HostProcesses, [firstPage], 3);
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(x => x.Source == InventorySource.HostProcesses, token));
            Assert.DoesNotContain("Usage", (await db.InventoryChanges.SingleAsync(token)).BeforeJson!);
            Assert.AreEqual(0, (await Read(InventorySource.HostListeners, "worker")).Total);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Finish_ProcessPartialRemainsQueryableWithoutReplacingCompleteBaseline() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_PartialObservationChanges", StringComparison.Ordinal));
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, token);
            await migrator.MigrateAsync(null, token);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = now.AddHours(-1);
            InventoryEntry item = new("linux:boot:42:1", "worker", NumericId: 42, ProcessStartedAt: start);

            async Task Publish(long generation, InventoryOutcome outcome, InventoryEntry[] items)
            {
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
                InventoryChunk chunk = new(5, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation,
                    InventorySource.HostProcesses, now, outcome, 0, 1, items.Length, measured.Bytes, InventoryDigest.Combine([measured.Digest]), items,
                    outcome == InventoryOutcome.Partial ? InventoryPartialReason.AccessDenied : null);
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }

            RuntimeQuery runtime = new(new TestFactory(options));
            Task<RuntimePage> Processes(int page = 1) => runtime.ReadAsync(owner.DeviceId, owner.AgentId,
                InventorySource.HostProcesses, null, null, null, null, page, token);
            await Publish(1, InventoryOutcome.Complete, [item]);
            InventoryEntry[] observed = Enumerable.Range(1, RuntimePage.PageSize + 1)
                .Select(pid => new InventoryEntry($"linux:boot:{pid}:1", "worker", NumericId: (uint)pid, ProcessStartedAt: start)).ToArray();
            await Publish(2, InventoryOutcome.Partial, observed);
            RuntimePage first = await Processes();
            Assert.IsTrue(first.IsPartial);
            Assert.AreEqual(observed.Length, first.Total);
            RuntimePage second = await Processes(2);
            Assert.IsTrue(second.IsPartial);
            Assert.AreEqual(observed[^1].NumericId, Assert.ContainsSingle(second.Items).Pid);
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(previous, token));
            InventoryQuery query = new(new TestFactory(options));
            DeviceInventoryView view = await query.GetAsync(owner.DeviceId, owner.AgentId, token);
            InventorySourceView source = view.Sources.Single();
            Assert.IsNotNull(source.CurrentSnapshotId);
            Assert.IsNotNull(source.PartialSnapshotId);
            Assert.AreEqual(InventoryPartialReason.AccessDenied, source.PartialReason);
            Assert.AreNotEqual(source.CurrentSnapshotId, source.PartialSnapshotId);
            Assert.IsNotNull(await query.GetChunkAsync(owner.DeviceId, owner.AgentId, InventorySource.HostProcesses, source.PartialSnapshotId.Value, 0, token));
            Assert.AreEqual(observed.Length, await db.InventoryChanges.CountAsync(change => change.Kind == (int)InventoryChangeKind.NewlyObserved, token));
            Assert.IsFalse(await db.InventoryChanges.AnyAsync(change => change.Kind == (int)InventoryChangeKind.Removed, token));

            await Publish(3, InventoryOutcome.Complete, []);
            Assert.IsFalse((await Processes()).IsPartial);
            Assert.IsNull(await query.GetChunkAsync(owner.DeviceId, owner.AgentId, InventorySource.HostProcesses, source.PartialSnapshotId.Value, 0, token));
            Assert.AreEqual(1, await db.InventoryChanges.CountAsync(change => change.Kind == (int)InventoryChangeKind.Removed, token));
            Assert.IsFalse(await db.InventoryChunks.AnyAsync(x => x.Generation == 2, token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_ProcessPartialIsClearedOnCapacityRejectionAndExpiry() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryEntry item = new("linux:boot:42:1", "worker", NumericId: 42, ProcessStartedAt: now);

            InventoryChunk Chunk(long generation, InventoryOutcome outcome, InventoryEntry[] items, int index = 0, int count = 1)
            {
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
                return new(5, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation, InventorySource.HostProcesses,
                    now, outcome, index, count, items.Length, measured.Bytes, InventoryDigest.Combine([measured.Digest]), items);
            }
            async Task Publish(InventoryChunk chunk)
            {
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }

            await Publish(Chunk(1, InventoryOutcome.Complete, [item]));
            await Publish(Chunk(2, InventoryOutcome.Partial, [item]));
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                InventoryChunk oversized = Chunk(3, InventoryOutcome.Partial, [item]) with { TotalBytes = InventoryChunkCodec.MaximumSnapshotBytes };
                InventoryStaging.Result rejected = await InventoryStaging.StoreAsync(db, owner, oversized, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.TooLarge, rejected.Disposition);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }
            Assert.IsFalse(await db.InventoryChunks.AnyAsync(x => x.Generation == 2, token));
            Assert.IsTrue(await db.InventoryChunks.AnyAsync(x => x.Generation == 1, token));
            await Publish(Chunk(4, InventoryOutcome.Partial, [item]));
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                // Stage the first of two chunks, then simulate the expiry worker closing it.
                InventoryChunk first = Chunk(5, InventoryOutcome.Partial, [item], 0, 2) with { TotalItems = 2 };
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, first, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Stored, staged.Disposition);
                await InventoryStaging.CloseExpiredAsync(db, staged.State!, staged.Snapshot!, now, token);
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }
            Assert.IsFalse(await db.InventoryChunks.AnyAsync(x => x.Generation == 4 || x.Generation == 5, token));
            Assert.IsTrue(await db.InventoryChunks.AnyAsync(x => x.Generation == 1, token));
        }, TestContext.CancellationToken);

    private sealed class TestFactory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    [TestMethod]
    public Task Finish_OnlyPublishesVerifiedCompleteSnapshotsAndPersistsChanges() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            async Task Publish(InventoryChunk chunk)
            {
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
            }

            await Publish(Chunk(1, InventoryOutcome.Complete, [new("one", "one", "1", "x64"), new("removed", "removed", "1", "x64")]));
            await Publish(Chunk(2, InventoryOutcome.Partial, []));
            InventorySourceState state = await db.InventorySources.SingleAsync(token);
            Assert.AreEqual(1L, state.CurrentGeneration);
            Assert.AreEqual(InventorySnapshotStatus.Partial, state.LastStatus);
            Assert.AreEqual(0, await db.InventoryChanges.CountAsync(token));

            await Publish(Chunk(3, InventoryOutcome.Complete, [new("one", "one", "2", "x64"), new("added", "added", "1", "x64")]));
            Assert.AreEqual(3L, state.CurrentGeneration);
            List<InventoryChangeRecord> changes = await db.InventoryChanges.AsNoTracking().ToListAsync(token);
            Assert.HasCount(3, changes);
            Assert.IsTrue(changes.All(x => x.RecordedAt == now));
            Assert.IsTrue(changes.All(x => x.ObservedAt == now.AddDays(-30)));
            Assert.Contains(x => x.Key == "one" && x.Kind == (int)InventoryChangeKind.Modified, changes);
            Assert.Contains(x => x.Key == "added" && x.Kind == (int)InventoryChangeKind.Added, changes);
            Assert.Contains(x => x.Key == "removed" && x.Kind == (int)InventoryChangeKind.Removed, changes);
            Assert.IsFalse(await db.InventoryChunks.AnyAsync(x => x.Generation == 1, token));

            InventoryChunk invalid = Chunk(4, InventoryOutcome.Complete, []) with { Digest = new byte[32] };
            await Publish(invalid);
            Assert.AreEqual(3L, state.CurrentGeneration);
            Assert.AreEqual(InventorySnapshotStatus.Rejected, state.LastStatus);
            Assert.AreEqual(InventoryRejectionReason.Integrity, state.LastRejectionReason);
            Assert.HasCount(3, await db.InventoryChanges.ToListAsync(token));
            await transaction.RollbackAsync(token);

            InventoryChunk Chunk(long generation, InventoryOutcome outcome, InventoryEntry[] items)
            {
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
                return new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation,
                    InventorySource.LinuxRpm, now.AddDays(-30), outcome, 0, 1, items.Length, measured.Bytes,
                    InventoryDigest.Combine([measured.Digest]), items);
            }
        }, TestContext.CancellationToken);
}
