using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Security.Domain.Integrity;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IntegrityStageTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Manifest_RejectsRegistryNamesThatDifferOnlyByCase()
    {
        IntegrityOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
        IntegrityItem[] items =
        [
            new IntegrityItem(IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["ÄPFEL"]), IntegrityItemKind.RegistryValue, new string('a', 64)),
            new IntegrityItem(IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["äpfel"]), IntegrityItemKind.RegistryValue, new string('a', 64))
        ];
        (int Bytes, byte[] Digest) measurement = IntegrityDigest.MeasureChunk(items);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        byte[] digest = IntegrityDigest.Combine([measurement.Digest]);
        IntegrityScan scan = new()
        { AgentId = owner.AgentId, DeviceId = owner.DeviceId, DeviceGeneration = owner.DeviceGeneration,
            ScopeId = Guid.CreateVersion7(), ScopeRevision = 1, SnapshotId = Guid.CreateVersion7(), Generation = 1,
            EnqueuedAt = now, ObservedAt = now, Outcome = IntegrityScanOutcome.Complete, ChunkCount = 1,
            TotalItems = items.Length, TotalBytes = measurement.Bytes, Digest = digest };
        IntegrityChunk chunk = new(6, Guid.CreateVersion7(), now, scan.ScopeId, 1, scan.SnapshotId, 1, now,
            IntegrityScanOutcome.Complete, false, null, 0, 1, items.Length, measurement.Bytes, digest, items);
        Assert.IsTrue(IntegrityManifest.Verify(scan, [chunk], owner));
        Assert.IsFalse(IntegrityManifest.Verify(scan, [chunk], owner, IntegrityChanges.RegistryKeys));
    }

    [TestMethod]
    public Task ChangeQuery_PaginatesTiedTimesAcrossAgentsAndRetiredScopes() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            Guid device = Guid.CreateVersion7();
            Guid scope = Guid.CreateVersion7();
            Guid[] agents = [Guid.CreateVersion7(), Guid.CreateVersion7()];
            DateTimeOffset now = DateTimeOffset.UtcNow;
            for (int index = 0; index < 55; index++)
            {
                IntegrityItem item = new(IntegrityKey.Create(IntegrityItemKind.File, [$"{index}"]), IntegrityItemKind.File, new string('a', 64));
                db.IntegrityChanges.Add(new IntegrityChangeRecord { AgentId = agents[index % 2], DeviceId = device,
                    ScopeId = scope, ScopeRevision = 1, Generation = 1, ObservedAt = now, RecordedAt = now,
                    Kind = (int)IntegrityChangeType.Added, Key = item.Key, AfterJson = System.Text.Json.JsonSerializer.Serialize(item), CoverageGap = true });
            }
            await db.SaveChangesAsync(token);
            IntegrityChangeQuery query = new(new Factory(options));
            DateTimeOffset from = now.AddMinutes(-1);
            DateTimeOffset until = now.AddMinutes(1);
            IntegrityChangePage first = await query.GetAsync(device, from, until, scope, null, token);
            Assert.HasCount(50, first.Items);
            Assert.IsNotNull(first.NextCursor);
            IntegrityChangePage second = await query.GetAsync(device, from, until, scope, first.NextCursor, token);
            Assert.HasCount(5, second.Items);
            Assert.IsNull(second.NextCursor);
            Assert.HasCount(55, first.Items.Concat(second.Items).Select(x => x.After!.Key).Distinct().ToArray());
            Assert.HasCount(2, first.Items.Concat(second.Items).Select(x => x.AgentId).Distinct().ToArray());
            Assert.IsEmpty((await query.GetAsync(device, from, until, Guid.CreateVersion7(), null, token)).Items);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => query.GetAsync(device, from, until, scope, "invalid", token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task RegistryDuplicateAcrossChunks_IsRejectedWithoutReplacingBaseline() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            Guid device = Guid.CreateVersion7();
            IntegrityOwner owner = new(Guid.CreateVersion7(), device, 1);
            IntegrityConfiguration? config = new(new Factory(options), new Devices(device), TimeProvider.System);
            IntegrityScopeInput? input = new(IntegrityScopeKind.Registry, "HKLM\\SOFTWARE", true,
                [], 3600, 100, 1048576, 10485760, 16, IntegrityRegistryView.Registry64);
            IntegrityScopeView created = (await config.CreateAsync(device, input, Guid.CreateVersion7(), token)).Scope!;
            IntegrityItem upper = new(IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["ÄPFEL"]), IntegrityItemKind.RegistryValue, new string('a', 64));
            IntegrityItem lower = upper with { Key = IntegrityKey.Create(IntegrityItemKind.RegistryValue, ["äpfel"]) };
            (int Bytes, byte[] Digest) first = IntegrityDigest.MeasureChunk([upper]);
            (int Bytes, byte[] Digest) second = IntegrityDigest.MeasureChunk([lower]);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntegrityStageWriter writer = new();
            async Task Stage(IntegrityChunk chunk)
            {
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                Assert.AreEqual(IntegrityStageResult.Accepted, await writer.StageAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), owner, chunk, now, token));
                await transaction.CommitAsync(token);
            }
            IntegrityChunk baseline = new(6, Guid.CreateVersion7(), now, created.Scope.Id, 1, Guid.CreateVersion7(), 1, now,
                IntegrityScanOutcome.Complete, false, null, 0, 1, 1, first.Bytes, IntegrityDigest.Combine([first.Digest]), [upper]);
            await Stage(baseline);
            Guid snapshot = Guid.CreateVersion7();
            byte[] digest = IntegrityDigest.Combine([first.Digest, second.Digest]);
            IntegrityChunk chunk = new(6, Guid.CreateVersion7(), now, created.Scope.Id, 1, snapshot, 2, now,
                IntegrityScanOutcome.Complete, false, null, 0, 2, 2, first.Bytes + second.Bytes, digest, [upper]);
            await Stage(chunk);
            await Stage(chunk with { BatchId = Guid.CreateVersion7(), ChunkIndex = 1, Items = [lower] });
            db.ChangeTracker.Clear();
            IntegrityScopeState state = await db.IntegrityScopeStates.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(1, state.CurrentGeneration);
            Assert.AreEqual(IntegrityCompletion.Rejected, state.LastStatus);
            Assert.AreEqual(baseline.SnapshotId, (await new IntegrityQuery(new Factory(options)).GetAsync(device, owner.AgentId, token)).Scopes[0].SnapshotId);
            Assert.IsEmpty(await db.IntegrityChanges.ToListAsync(token));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task CompletePartialAndChangedPolicy_ProtectBaselineAndRecordGaps() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);

            Guid device = Guid.CreateVersion7();
            Guid actor = Guid.CreateVersion7();
            IntegrityOwner owner = new(Guid.CreateVersion7(), device, 1);
            IntegrityConfiguration? config = new(new Factory(options), new Devices(device), TimeProvider.System);
            IntegrityScopeInput? input = new(IntegrityScopeKind.Directory, "/srv/app", true,
                [], 3600, 1000, 1048576, 10485760, 16);
            IntegrityScopeView? created = (await config.CreateAsync(device, input, actor, token)).Scope!;
            Fixtures.RecordingDetectionTimeline timeline = new();
            IntegrityStageWriter writer = new(timeline);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntegrityItem first = new(IntegrityKey.Create(IntegrityItemKind.File, ["first"]), IntegrityItemKind.File, new string('a', 64));
            IntegrityItem second = new(IntegrityKey.Create(IntegrityItemKind.File, ["second"]), IntegrityItemKind.File, new string('b', 64));

            IntegrityChunk Chunk(long generation, long revision, IntegrityScanOutcome outcome, IntegrityItem[] items, bool gap = false,
                IntegrityPartialReason? reason = null)
            {
                (int Bytes, byte[] Digest) measurement = IntegrityDigest.MeasureChunk(items);
                return new(6, Guid.CreateVersion7(), now, created.Scope.Id, revision, Guid.CreateVersion7(), generation, now,
                    outcome, gap, reason, 0, 1, items.Length, measurement.Bytes, IntegrityDigest.Combine([measurement.Digest]), items);
            }
            async Task<IntegrityStageResult> Stage(IntegrityOwner who, IntegrityChunk chunk)
            {
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                IntegrityStageResult result = await writer.StageAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), who, chunk, now, token);
                if (result is IntegrityStageResult.Accepted or IntegrityStageResult.SnapshotTooLarge) await transaction.CommitAsync(token);
                return result;
            }

            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(owner, Chunk(1, 1, IntegrityScanOutcome.Complete, [first, second])));
            Assert.AreEqual(0, await db.IntegrityChanges.CountAsync(token));
            Assert.IsEmpty(timeline.Entries);
            IntegrityQuery query = new(new Factory(options));
            DeviceIntegrityView current = await query.GetAsync(device, owner.AgentId, token);
            Assert.HasCount(1, current.Scopes);
            IntegrityScopeMonitoringView baseline = current.Scopes[0];
            Assert.IsNotNull(baseline.SnapshotId);
            Assert.AreEqual(1, baseline.BaselineRevision);
            IntegritySnapshotChunkView? baselineChunk = await query.GetChunkAsync(device, owner.AgentId, created.Scope.Id, baseline.SnapshotId.Value, 0, token);
            Assert.IsNotNull(baselineChunk);
            Assert.HasCount(2, baselineChunk.Items);
            Assert.IsNull(await query.GetChunkAsync(Guid.CreateVersion7(), owner.AgentId, created.Scope.Id, baseline.SnapshotId.Value, 0, token));
            Assert.IsNull(await query.GetChunkAsync(device, Guid.CreateVersion7(), created.Scope.Id, baseline.SnapshotId.Value, 0, token));
            Assert.IsNull((await query.GetAsync(device, null, token)).Scopes[0].SnapshotId);
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(owner, Chunk(2, 1, IntegrityScanOutcome.Partial, [first], true, IntegrityPartialReason.AccessDenied)));
            db.ChangeTracker.Clear();
            IntegrityScopeState state = await db.IntegrityScopeStates.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(1, state.CurrentGeneration);
            Assert.AreEqual(IntegrityCompletion.Partial, state.LastStatus);
            Assert.AreEqual(IntegrityPartialReason.AccessDenied, state.LastPartialReason);
            Assert.AreEqual(0, await db.IntegrityChanges.CountAsync(token));
            Assert.IsEmpty(timeline.Entries);
            await using (IDbContextTransaction failedTimeline = await db.Database.BeginTransactionAsync(token))
            {
                IntegrityStageWriter failing = new(new Fixtures.FailingDetectionTimeline());
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failing.StageAsync(db.Database.GetDbConnection(), failedTimeline.GetDbTransaction(), owner,
                    Chunk(3, 1, IntegrityScanOutcome.Complete, [first], true), now, token));
                await failedTimeline.RollbackAsync(token);
            }
            Assert.AreEqual(0, await db.IntegrityChanges.CountAsync(token));
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(owner, Chunk(3, 1, IntegrityScanOutcome.Complete, [first], true)));
            db.ChangeTracker.Clear();
            IntegrityChangeRecord removed = await db.IntegrityChanges.SingleAsync(token);
            Assert.AreEqual(3, removed.Kind);
            Assert.AreEqual(second.Key, removed.Key);
            Assert.IsTrue(removed.CoverageGap);
            Contracts.Events.EventTimelineEntry entry = Assert.ContainsSingle(timeline.Entries);
            Assert.AreEqual("integrity", entry.Source);
            Assert.AreEqual(device, entry.ResourceId);
            Assert.Contains(second.Key, entry.Summary);
            Assert.Contains("採集有缺口", entry.Evidence);
            IntegrityChangePage history = await new IntegrityChangeQuery(new Factory(options)).GetAsync(device, now.AddMinutes(-1), now.AddMinutes(1), null, null, token);
            Assert.HasCount(1, history.Items);
            Assert.AreEqual(IntegrityChangeType.Removed, history.Items[0].Kind);
            Assert.IsTrue(history.Items[0].CoverageGap);
            Assert.IsEmpty((await new IntegrityChangeQuery(new Factory(options)).GetAsync(Guid.CreateVersion7(), now.AddMinutes(-1), now.AddMinutes(1), null, null, token)).Items);
            Assert.IsNull(await query.GetChunkAsync(device, owner.AgentId, created.Scope.Id, baseline.SnapshotId.Value, 0, token));
            Assert.AreEqual(IntegrityStageResult.Expired, await Stage(owner, Chunk(2, 1, IntegrityScanOutcome.Complete, [second])));
            Assert.AreEqual(IntegrityStageResult.Expired, await Stage(owner, Chunk(3, 1, IntegrityScanOutcome.Complete, [first], true)));
            Assert.HasCount(1, timeline.Entries);
            Assert.AreEqual(IntegrityStageResult.Conflict, await Stage(owner with { DeviceId = Guid.CreateVersion7() }, Chunk(4, 1, IntegrityScanOutcome.Complete, [first])));
            IntegrityScopeView updated = (await config.UpdateAsync(device, created.Scope.Id, input with { Root = "/srv/new" }, created.Version, actor, token)).Scope!;
            Assert.AreEqual(IntegrityStageResult.Conflict, await Stage(owner, Chunk(4, 1, IntegrityScanOutcome.Complete, [])));
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(owner, Chunk(4, updated.Scope.Revision, IntegrityScanOutcome.Complete, [])));
            Assert.AreEqual(1, await db.IntegrityChanges.CountAsync(token));
            (int Bytes, byte[] Digest) firstChunk = IntegrityDigest.MeasureChunk([first]);
            (int Bytes, byte[] Digest) secondChunk = IntegrityDigest.MeasureChunk([second]);
            IntegrityChunk pending = new(6, Guid.CreateVersion7(), now, created.Scope.Id, updated.Scope.Revision, Guid.CreateVersion7(), 5,
                now, IntegrityScanOutcome.Complete, false, null, 0, 2, 2, firstChunk.Bytes + secondChunk.Bytes,
                IntegrityDigest.Combine([firstChunk.Digest, secondChunk.Digest]), [first]);
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(owner, pending));
            Assert.AreEqual(IntegrityConfigurationStatus.Success,
                (await config.RetireAsync(device, created.Scope.Id, updated.Version, actor, token)).Status);
            IntegrityExpiry expiry = new(new Factory(options));
            Assert.IsGreaterThan(0, await expiry.RunAsync(token));
            db.ChangeTracker.Clear();
            IntegrityScopeState retiredState = await db.IntegrityScopeStates.AsNoTracking().SingleAsync(token);
            Assert.IsNull(retiredState.CurrentGeneration);
            Assert.IsNull(retiredState.ActiveGeneration);
            Assert.AreEqual(5, retiredState.ClosedGeneration);
            Assert.AreEqual(IntegrityCompletion.Expired, retiredState.LastStatus);
            Assert.AreEqual(pending.SnapshotId, retiredState.LastSnapshotId);
            Assert.AreEqual(0, await db.IntegrityChunks.CountAsync(token));
            Assert.AreEqual(1, await db.IntegrityChanges.CountAsync(token));
            Assert.IsEmpty((await query.GetAsync(device, owner.AgentId, token)).Scopes);
            Assert.HasCount(1, (await new IntegrityChangeQuery(new Factory(options)).GetAsync(device, now.AddMinutes(-1), now.AddMinutes(1), created.Scope.Id, null, token)).Items);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task YaraBinding_ScansOnlyChangedFilesAndSnapshotsTheRuleSet() =>
        Fixtures.ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString).Options;
            await using SecurityAnalysisDbContext db = new(options);
            Guid device = Guid.CreateVersion7(), actor = Guid.CreateVersion7();
            IntegrityOwner owner = new(Guid.CreateVersion7(), device, 1);
            Factory factory = new(options);
            IntegrityConfiguration config = new(factory, new Devices(device), TimeProvider.System);
            IntegrityScopeInput input = new(IntegrityScopeKind.Directory, "/srv/app", true, [], 60, 100, 1024, 102400, 4);
            IntegrityScopeView created = (await config.CreateAsync(device, input, actor, token)).Scope!;
            YaraLibrary library = new(factory);
            const string original = "rule Demo { condition: false }";
            Assert.IsTrue(await library.SaveAsync(new("Test", original, null, actor), token));
            YaraRule rule = Assert.ContainsSingle(await library.ListAsync(token));
            Assert.IsFalse(YaraLibrary.ValidRules("include \"other.yar\""));
            Assert.IsTrue(await library.AssignScopeAsync(device, new(created.Scope.Id, created.Version, rule.Id, actor), token));
            Assert.IsFalse(await library.DeleteAsync(rule.Id, rule.Version, token));
            IntegrityStageWriter writer = new();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntegrityItem File(string name, char hash) => new(IntegrityKey.Create(IntegrityItemKind.File, [name]), IntegrityItemKind.File, new string(hash, 64));
            async Task<IntegrityStageResult> Stage(long generation, params IntegrityItem[] items)
            {
                (int bytes, byte[] digest) = IntegrityDigest.MeasureChunk(items);
                IntegrityChunk chunk = new(6, Guid.CreateVersion7(), now, created.Scope.Id, 1, Guid.CreateVersion7(), generation, now,
                    IntegrityScanOutcome.Complete, false, null, 0, 1, items.Length, bytes, IntegrityDigest.Combine([digest]), items);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                IntegrityStageResult result = await writer.StageAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), owner, chunk, now, token);
                await tx.CommitAsync(token);
                return result;
            }
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(1, File("a", 'a'), File("b", 'b'), File("c", 'c')));
            Assert.IsFalse(await db.YaraScans.AnyAsync(token));
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(2, File("a", 'a'), File("b", 'd'), File("d", 'd')));
            Assert.AreEqual(IntegrityStageResult.Expired, await Stage(2, File("a", 'a')));
            Assert.IsTrue(await library.SaveAsync(new("Test", "rule New { condition: true }", null, actor, rule.Id, rule.Version), token));
            YaraScans scans = new(factory, TimeProvider.System);
            YaraScanJob job = Assert.ContainsSingle(await scans.ListAsync(device, token));
            Assert.AreEqual(original, job.Request.Rules);
            Assert.AreEqual("/srv/app", job.Request.FilePath);
            Assert.IsTrue(job.Request.Directory);
            Assert.AreSequenceEqual(new[] { "f/+b", "f/+d" }, job.Request.ChangedKeys!);
            YaraScope binding = Assert.ContainsSingle(await library.ScopesAsync(device, token));
            Assert.IsTrue(await library.AssignScopeAsync(device, new(binding.Id, binding.Version, null, actor), token));
            Assert.AreEqual(IntegrityStageResult.Accepted, await Stage(3, File("e", 'a')));
            Assert.AreEqual(1, await db.YaraScans.CountAsync(token));
            Assert.IsTrue(await library.DeleteAsync(rule.Id, (await library.GetAsync(rule.Id, token))!.Version, token));
        }, TestContext.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    private sealed class Devices(Guid deviceId) : IDeviceAgentSource
    {
        public Task<DeviceAgentState?> GetAsync(Guid id, CancellationToken token) => Task.FromResult(id == deviceId ? new DeviceAgentState(id, 1, true) : null);
    }
}
