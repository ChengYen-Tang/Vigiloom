using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InventoryStageWriterTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Stage_BusyPublicationRollsBackLastChunkAndRetryPublishes() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryEntry[] first = [new("one", "one", "1", "x64")];
            InventoryEntry[] second = [new("two", "two", "1", "x64")];
            (int Bytes, byte[] Digest) a = InventoryDigest.MeasureChunk(first);
            (int Bytes, byte[] Digest) b = InventoryDigest.MeasureChunk(second);
            InventoryChunk chunk = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 2, 2, a.Bytes + b.Bytes,
                InventoryDigest.Combine([a.Digest, b.Digest]), first);
            InventoryChunk last = chunk with { BatchId = Guid.CreateVersion7(), ChunkIndex = 1, Items = second };
            InventoryPublicationGate gate = new(1);
            InventoryStageWriter writer = new(gate);
            await using (System.Data.Common.DbTransaction tx = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, tx, owner, chunk, now, token));
                await tx.CommitAsync(token);
            }
            Assert.IsTrue(gate.TryEnter());
            try
            {
                await using System.Data.Common.DbTransaction tx = await connection.BeginTransactionAsync(token);
                Assert.AreEqual(InventoryStageResult.CapacityExceeded, await writer.StageAsync(connection, tx, owner, last, now, token));
                await tx.RollbackAsync(token);
            }
            finally { gate.Exit(); }
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(token));
            Assert.IsNull((await db.InventorySources.AsNoTracking().SingleAsync(token)).CurrentGeneration);
            await using (System.Data.Common.DbTransaction tx = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, tx, owner, last, now, token));
                await tx.CommitAsync(token);
            }
            Assert.AreEqual(2, await db.InventoryChunks.CountAsync(token));
            Assert.AreEqual(1L, (await db.InventorySources.AsNoTracking().SingleAsync(token)).CurrentGeneration);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_HostHardwareSourcesAreAcceptedByMigratedSchema() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 0);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (InventorySource source in new[] { InventorySource.HostNetwork, InventorySource.HostVolumes, InventorySource.HostNetwork })
            {
                bool partial = source == InventorySource.HostNetwork && await db.InventorySources.AnyAsync(token);
                InventoryEntry[] entries = source != InventorySource.HostNetwork || partial ? [] :
                    [new("interface:eth0", "LAN", ResourceType: "interface", MacAddress: "00:11:22:33:44:55"),
                     new("address:eth0|192.0.2.5", "192.0.2.5", ResourceType: "address", ParentKey: "interface:eth0", Address: "192.0.2.5")];
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(entries);
                InventoryChunk chunk = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), partial ? 2 : 1, source,
                    now, partial ? InventoryOutcome.Partial : InventoryOutcome.Complete, 0, 1, entries.Length,
                    measured.Bytes, InventoryDigest.Combine([measured.Digest]), entries);
                await using System.Data.Common.DbTransaction transaction = await connection.BeginTransactionAsync(token);
                Assert.AreEqual(InventoryStageResult.Accepted, await new InventoryStageWriter().StageAsync(connection, transaction, owner, chunk, now, token));
                await transaction.CommitAsync(token);
            }
            Assert.AreEqual(2, await db.InventorySources.CountAsync(token));
            InventoryQuery query = new(new PooledDbContextFactory<SecurityAnalysisDbContext>(options));
            NetworkInventorySnapshot? current = await query.GetNetworkAsync(owner.DeviceId, owner.AgentId, 0, token);
            Assert.IsNotNull(current);
            Assert.AreEqual(1L, current.Generation);
            NetworkAdapterInfo adapter = Assert.ContainsSingle(current.Adapters);
            Assert.AreEqual("eth0", adapter.Id);
            Assert.AreEqual("00:11:22:33:44:55", adapter.MacAddress);
            Assert.AreEqual("192.0.2.5", Assert.ContainsSingle(adapter.Addresses));
            Assert.IsNull(await query.GetNetworkAsync(owner.DeviceId, owner.AgentId, 1, token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_UsesCallerTransactionAndDoesNotCloseItsConnection() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using System.Data.Common.DbTransaction transaction = await connection.BeginTransactionAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([]);
            InventoryChunk chunk = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 0, measured.Bytes,
                InventoryDigest.Combine([measured.Digest]), []);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);

            InventoryStageWriter writer = new();
            Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, transaction, owner, chunk, now, token));
            Assert.AreEqual(System.Data.ConnectionState.Open, connection.State);
            await transaction.RollbackAsync(token);
            Assert.AreEqual(0, await db.InventorySources.CountAsync(token));
            Assert.AreEqual(0, await db.InventorySnapshots.CountAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_FailedSupersessionCanRollBackToCommittedStaging() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryEntry[] items = [new("a", "a", "1", "x64")];
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
            InventoryChunk old = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 2, 2, measured.Bytes * 2L,
                InventoryDigest.Combine([measured.Digest, measured.Digest]), items);
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryStageWriter writer = new();
            await using (System.Data.Common.DbTransaction initial = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, initial, owner, old, now, token));
                await initial.CommitAsync(token);
            }
            await using (System.Data.Common.DbTransaction replacement = await connection.BeginTransactionAsync(token))
            {
                InventoryChunk malformed = old with { Generation = 2, SnapshotId = Guid.CreateVersion7(), BatchId = Guid.CreateVersion7(), TotalBytes = 4 };
                Assert.AreEqual(InventoryStageResult.Conflict, await writer.StageAsync(connection, replacement, owner, malformed, now, token));
                await replacement.RollbackAsync(token);
            }
            InventorySourceState source = await db.InventorySources.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(1L, source.ActiveGeneration);
            Assert.AreEqual(0L, source.ClosedGeneration);
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(token));
            Assert.AreEqual(1, await db.InventorySnapshots.CountAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_PublicationFailureRollsBackDeletedOldChunksAndWrittenChanges() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Fixtures.RecordingDetectionTimeline timeline = new();
            InventoryStageWriter writer = new(timeline);
            InventoryChunk Chunk(long generation, string version)
            {
                InventoryEntry[] entries = [new("package", "package", version, "x64")];
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(entries);
                return new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation,
                    InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 1,
                    measured.Bytes, InventoryDigest.Combine([measured.Digest]), entries);
            }
            await using (System.Data.Common.DbTransaction initial = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, initial, owner, Chunk(1, "1"), now, token));
                await initial.CommitAsync(token);
            }
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER [security].[TestFailChangeInsert] ON [security].[InventoryChanges]
                AFTER INSERT AS THROW 51042, 'Injected publication failure', 1;
                """, token);
            await using (System.Data.Common.DbTransaction replacement = await connection.BeginTransactionAsync(token))
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => writer.StageAsync(connection, replacement, owner, Chunk(2, "2"), now, token));
                await replacement.RollbackAsync(token);
            }
            InventorySourceState source = await db.InventorySources.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(1L, source.CurrentGeneration);
            Assert.AreEqual(1L, source.ClosedGeneration);
            Assert.IsNull(source.ActiveGeneration);
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(token));
            Assert.AreEqual(1, await db.InventorySnapshots.CountAsync(token));
            Assert.AreEqual(0, await db.InventoryChanges.CountAsync(token));
            Assert.IsEmpty(timeline.Entries);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER [security].[TestFailChangeInsert]", token);
            await using (System.Data.Common.DbTransaction failedTimeline = await connection.BeginTransactionAsync(token))
            {
                InventoryStageWriter failingWriter = new(new Fixtures.FailingDetectionTimeline());
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failingWriter.StageAsync(connection, failedTimeline, owner, Chunk(2, "2"), now, token));
                await failedTimeline.RollbackAsync(token);
            }
            Assert.AreEqual(0, await db.InventoryChanges.CountAsync(token));
            await using (System.Data.Common.DbTransaction replacement = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, replacement, owner, Chunk(2, "2"), now, token));
                await replacement.CommitAsync(token);
            }
            Contracts.Events.EventTimelineEntry entry = Assert.ContainsSingle(timeline.Entries);
            Assert.AreEqual("inventory", entry.Source);
            Assert.AreEqual(owner.DeviceId, entry.ResourceId);
            Assert.Contains("package", entry.Summary);
            await using (System.Data.Common.DbTransaction duplicate = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Expired, await writer.StageAsync(connection, duplicate, owner, Chunk(2, "2"), now, token));
                await duplicate.CommitAsync(token);
            }
            Assert.HasCount(1, timeline.Entries);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_LaterChangeBatchFailureRollsBackEarlierBatch() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            InventoryStageWriter writer = new();
            (int Bytes, byte[] Digest) baselineMeasure = InventoryDigest.MeasureChunk([]);
            InventoryChunk baseline = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 0, baselineMeasure.Bytes,
                InventoryDigest.Combine([baselineMeasure.Digest]), []);
            await using (System.Data.Common.DbTransaction initial = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, initial, owner, baseline, now, token));
                await initial.CommitAsync(token);
            }
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [security].[InventoryChanges] ADD CONSTRAINT [TestRejectLast] CHECK ([Key] <> 'p128')", token);
            InventoryEntry[][] items =
            [
                Enumerable.Range(0, 100).Select(i => new InventoryEntry($"p{i:000}", $"p{i:000}", "1", "x64")).ToArray(),
                Enumerable.Range(100, 29).Select(i => new InventoryEntry($"p{i:000}", $"p{i:000}", "1", "x64")).ToArray()
            ];
            (int Bytes, byte[] Digest)[] measurements = items.Select(InventoryDigest.MeasureChunk).ToArray();
            byte[] digest = InventoryDigest.Combine(measurements.Select(x => x.Digest).ToArray());
            Guid snapshotId = Guid.CreateVersion7();
            InventoryChunk[] chunks = Enumerable.Range(0, 2).Select(i => new InventoryChunk(4, Guid.CreateVersion7(), now, snapshotId, 2,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, i, 2, 129,
                measurements.Sum(x => (long)x.Bytes), digest, items[i])).ToArray();
            await using (System.Data.Common.DbTransaction first = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await writer.StageAsync(connection, first, owner, chunks[0], now, token));
                await first.CommitAsync(token);
            }
            await using (System.Data.Common.DbTransaction last = await connection.BeginTransactionAsync(token))
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => writer.StageAsync(connection, last, owner, chunks[1], now, token));
                await last.RollbackAsync(token);
            }
            InventorySourceState source = await db.InventorySources.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(1L, source.CurrentGeneration);
            Assert.AreEqual(2L, source.ActiveGeneration);
            Assert.AreEqual(0, await db.InventoryChanges.CountAsync(token));
            Assert.AreEqual(2, await db.InventoryChunks.CountAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task Stage_OverQuotaRecordsTerminalFenceWithoutReceipt() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 0);
            InventorySourceState source = new(owner, InventorySource.HostSystem) { ClosedGeneration = 1, CurrentGeneration = 1 };
            InventoryChunk reserved = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1,
                InventorySource.HostSystem, now, InventoryOutcome.Complete, 0, 1, 0,
                InventoryChunkCodec.MaximumSnapshotBytes - 1, new byte[32], []);
            InventorySnapshot current = new(owner, reserved, now)
            {
                Status = InventorySnapshotStatus.Complete, FinishedAt = now, ReceivedChunks = 1,
                ReceivedItems = 0, ReceivedBytes = reserved.TotalBytes
            };
            db.InventorySources.Add(source);
            db.InventorySnapshots.Add(current);
            await db.SaveChangesAsync(token);
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk([]);
            InventoryChunk over = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 5,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 0, measured.Bytes,
                InventoryDigest.Combine([measured.Digest]), []);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            InventoryEntry[] oldItems = [new("old", "old", "1", "x64")];
            (int Bytes, byte[] Digest) oldMeasure = InventoryDigest.MeasureChunk(oldItems);
            InventoryChunk pending = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 3,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Partial, 0, 2, 2, oldMeasure.Bytes * 2L,
                InventoryDigest.Combine([oldMeasure.Digest, oldMeasure.Digest]), oldItems);
            await using (System.Data.Common.DbTransaction pendingTransaction = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Accepted, await new InventoryStageWriter().StageAsync(connection, pendingTransaction, owner, pending, now, token));
                await pendingTransaction.CommitAsync(token);
            }
            await using (System.Data.Common.DbTransaction tx = await connection.BeginTransactionAsync(token))
            {
                InventoryStageResult result = await new InventoryStageWriter().StageAsync(connection, tx, owner, over, now, token);
                Assert.AreEqual(InventoryStageResult.SnapshotTooLarge, result);
                await tx.CommitAsync(token);
            }
            db.ChangeTracker.Clear();
            InventorySourceState rejectedSource = await db.InventorySources.AsNoTracking().SingleAsync(x => x.Source == InventorySource.LinuxDpkg, token);
            Assert.AreEqual(5L, rejectedSource.ClosedGeneration);
            Assert.AreEqual(InventorySnapshotStatus.Rejected, rejectedSource.LastStatus);
            Assert.AreEqual(InventoryRejectionReason.Capacity, rejectedSource.LastRejectionReason);
            Assert.IsNull(rejectedSource.ActiveGeneration);
            Assert.IsNull(rejectedSource.CurrentGeneration);
            Assert.AreEqual(InventorySnapshotStatus.Rejected,
                (await db.InventorySnapshots.AsNoTracking().SingleAsync(x => x.Source == InventorySource.LinuxDpkg && x.Generation == 5, token)).Status);
            Assert.AreEqual(InventorySnapshotStatus.Expired,
                (await db.InventorySnapshots.AsNoTracking().SingleAsync(x => x.Source == InventorySource.LinuxDpkg && x.Generation == 3, token)).Status);
            Assert.AreEqual(0, await db.InventoryChunks.CountAsync(x => x.Source == InventorySource.LinuxDpkg, token));
            await using (System.Data.Common.DbTransaction retry = await connection.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InventoryStageResult.Expired, await new InventoryStageWriter().StageAsync(connection, retry, owner, over, now, token));
                IReadOnlyList<InventorySourceStatus> statuses = await new InventoryStatusReader().ReadAsync(connection, retry, owner, token);
                InventorySourceStatus status = statuses.Single(x => x.Source == InventorySource.LinuxDpkg);
                Assert.AreEqual(5L, status.HighWaterGeneration);
                Assert.AreEqual(InventoryCompletion.Rejected, status.LastStatus);
                Assert.AreEqual(InventoryRejectionReason.Capacity, status.LastRejectionReason);
                Assert.AreEqual(over.SnapshotId, status.LastSnapshotId);
                await retry.RollbackAsync(token);
            }
        }, TestContext.CancellationToken);
}
