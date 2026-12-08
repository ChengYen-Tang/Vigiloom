using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Data.SqlClient;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Resources;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Intelligence.Baselines;
using Vigiloom.Security.Application.Baseline;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IntelligencePublicationTests(TestContext context)
{
    [TestMethod]
    public Task CustomBaselineDraftActivationAndRollbackPreserveVersions() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            Factory<SecurityAnalysisDbContext> contexts = new(() => new(options));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            CustomBaselineStage stage = new(contexts, TimeProvider.System);
            BaselineSource baseline = new(contexts, TimeProvider.System);
            RecordingAudit audit = new();
            IntelligencePublication publication = new(contexts, audit, TimeProvider.System);
            Guid actor = Guid.CreateVersion7();
            BaselineCheck check = new("draft", "SSH permissions", "linux", ["ubuntu:24.04"], BaselineSources.LinuxShadowOperation,
                "/etc/ssh/sshd_config", "0600", "https://example.test/policy", "local");
            CustomBaselineStageResult? first = await stage.SaveAsync(null, null, check, actor, token);
            Assert.AreEqual(CustomBaselineStageStatus.Staged, first.Status);
            Guid source = first.SourceId!.Value; Guid firstRevision = first.RevisionId!.Value;
            string? key = $"{BaselineSources.LocalPrefix}{source:D}";
            Assert.AreEqual(BaselineSourceAvailability.NoActiveRevision, (await baseline.GetActiveAsync(key, token)).Availability);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, firstRevision, null, "", false, actor, token));
            BaselineSourceSnapshot? activeFirst = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual("0600", activeFirst.Check!.Expected);
            Guid device = Guid.CreateVersion7(); Guid agent = Guid.CreateVersion7();
            InventoryOwner owner = new(agent, device, 1);
            InventoryConfiguration inventory = new(contexts, new DeviceSource(device), TimeProvider.System);
            RecordingAudit exceptionAudit = new();
            BaselineExceptions exceptions = new(contexts, inventory, baseline, exceptionAudit, TimeProvider.System);
            BaselineQuery? reader = new(contexts, new Owner(owner), inventory, baseline, new NoSync(), new Notes(exceptionAudit), TimeProvider.System);
            async Task RecordAsync(string activationVersion)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                BaselineResult result = new(source, firstRevision, activationVersion, activeFirst.Check.Id, now, "ubuntu:24.04", BaselineOutcome.Fail, "mode 640");
                BaselineBatch batch = new(BaselineBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [result]);
                await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
                await db.Database.OpenConnectionAsync(token);
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                Assert.IsTrue(await new BaselineWriter().WriteAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), agent, device, 1, batch, now, token));
                await transaction.CommitAsync(token);
            }
            await RecordAsync(activeFirst.ActivationVersion!);
            Assert.IsTrue((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            Assert.AreEqual(BaselineExceptionStatus.Recorded, await exceptions.RecordAsync(device, key, firstRevision, "Temporary exception", actor, token));
            CustomBaselineDraft? draft = await stage.ReadDraftAsync(source, firstRevision, token);
            CustomBaselineStageResult? second = await stage.SaveAsync(source, draft!.SourceVersion, check with { Expected = "0640" }, actor, token);
            Assert.AreEqual(CustomBaselineStageStatus.Staged, second.Status);
            Assert.AreEqual(firstRevision, (await baseline.GetActiveAsync(key, token)).RevisionId);
            Guid secondRevision = second.RevisionId!.Value;
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, secondRevision, firstRevision, activeFirst.ActivationVersion!, false, actor, token));
            BaselineSourceSnapshot? activeSecond = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual("0640", activeSecond.Check!.Expected);
            BaselineCheckView? changed = (await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key);
            Assert.IsFalse(changed.Latest!.Current); Assert.AreEqual("0600", changed.Latest.Definition!.Expected);
            Assert.AreEqual("Temporary exception", Assert.ContainsSingle(changed.Notes!).Reason);
            Assert.AreEqual(BaselineExceptionStatus.VersionChanged, await exceptions.RecordAsync(device, key, firstRevision, "Old version", actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, firstRevision, secondRevision, activeSecond.ActivationVersion!, false, actor, token));
            BaselineSourceSnapshot? restored = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual(firstRevision, restored.RevisionId); Assert.AreEqual("0600", restored.Check!.Expected);
            Assert.AreNotEqual(activeFirst.ActivationVersion, restored.ActivationVersion);
            Assert.IsFalse((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            await RecordAsync(restored.ActivationVersion!);
            Assert.IsTrue((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            await using SecurityAnalysisDbContext verify = contexts.CreateDbContext();
            IntelligenceActivationEvent[] events = await verify.IntelligenceActivationEvents.Where(x => x.SourceId == source).ToArrayAsync(token);
            Assert.HasCount(3, events); Assert.IsTrue(events.All(x => x.ActorId == actor && !x.Scheduled));
            Assert.HasCount(3, audit.Entries); Assert.IsTrue(audit.Entries.All(x => x.ActorId == actor));
        }, context.CancellationToken);

    [TestMethod]
    public Task Revocation_IsAuditedAtomicallyAndInvalidatesActiveSelection() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Factory<SecurityAnalysisDbContext> contexts = new(() => new(securityOptions));
            Factory<OperationsDbContext> operations = new(() => new(operationOptions));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = operations.CreateDbContext()) await db.Database.MigrateAsync(token);
            IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            IntelligenceRevision revision = Revision(source.Id, 1, 1);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); await db.SaveChangesAsync(token); }
            Guid actor = Guid.CreateVersion7();
            IntelligencePublication publication = new(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, revision.Id, null, "", false, actor, token));
            string oldVersion = await VersionAsync(contexts, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => new IntelligenceRevocation(contexts, new FailingAudit(), TimeProvider.System)
                .RevokeAsync(source.Id, revision.Id, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) Assert.IsFalse((await db.IntelligenceRevisions.SingleAsync(token)).Revoked);
            IntelligenceRevocation revocation = new(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligenceRevocationResult.Revoked, await revocation.RevokeAsync(source.Id, revision.Id, actor, token));
            Assert.AreEqual(IntelligenceRevocationResult.AlreadyRevoked, await revocation.RevokeAsync(source.Id, revision.Id, actor, token));
            Assert.AreNotEqual(oldVersion, await VersionAsync(contexts, token));
            Assert.IsTrue((await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single().ActiveUnavailable);
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, revision.Id, revision.Id,
                await VersionAsync(contexts, token), false, actor, token));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            OperationAuditPage audit = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-5), now.AddMinutes(1)), token);
            Assert.ContainsSingle(x => x.IntelligenceRevocation?.RevisionId == revision.Id, audit.Items);
        }, context.CancellationToken);

    [TestMethod]
    public Task Selection_AndAuditAreAtomic_AndReductionNeedsConfirmation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Factory<SecurityAnalysisDbContext> contexts = new(() => new SecurityAnalysisDbContext(securityOptions));
            Factory<OperationsDbContext> operations = new(() => new OperationsDbContext(operationsOptions));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = operations.CreateDbContext()) await db.Database.MigrateAsync(token);
            IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            IntelligenceRevision first = Revision(source.Id, 100, 1);
            IntelligenceRevision reduced = Revision(source.Id, 80, 2);
            IntelligenceRevision? revoked = Revision(source.Id, 90, 3);
            revoked.Revoked = true;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceRevisions.AddRange(first, reduced, revoked);
                await db.SaveChangesAsync(token);
            }
            Guid actor = Guid.CreateVersion7();
            IntelligenceStatus status = new(contexts, TimeProvider.System);
            IntelligenceSourceView initial = (await status.GetSourcesAsync(1, token)).Items.Single();
            Assert.IsNotNull(initial.Description);
            Assert.AreEqual("known-exploited-vulnerabilities", initial.Description.Category);
            Assert.AreEqual(KevUpdate.LicenseEvidence, initial.Description.LicenseEvidence);
            Assert.IsNull(initial.ActiveRevisionId);
            Assert.AreEqual("", initial.ActivationVersion);
            IntelligencePublication publication = new(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, first.Id, null, "", false, actor, token));
            string firstVersion = await VersionAsync(contexts, token);
            Assert.AreEqual(IntelligencePublicationResult.Unchanged, await publication.ActivateAsync(source.Id, first.Id, first.Id, firstVersion, false, actor, token));
            Assert.AreEqual(firstVersion, await VersionAsync(contexts, token));
            Assert.AreEqual(IntelligencePublicationResult.Conflict, await publication.ActivateAsync(source.Id, reduced.Id, null, "", false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publication.ActivateScheduledAsync(source.Id, reduced.Id, first.Id, firstVersion, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, revoked.Id, first.Id, firstVersion, true, actor, token));
            IntelligencePublication failing = new(contexts, new FailingAudit(), TimeProvider.System);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                Assert.AreEqual(first.Id, (await db.IntelligenceActivations.SingleAsync(token)).RevisionId);
                Assert.AreEqual(1, await db.IntelligenceActivationEvents.CountAsync(token));
            }
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            string reducedVersion = await VersionAsync(contexts, token);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, first.Id, reduced.Id, reducedVersion, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Conflict, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            OperationAuditPage page = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-10), now.AddMinutes(1)), token);
            Assert.HasCount(3, page.Items);
            Assert.Contains(x => x.IntelligenceRevision?.LargeReductionConfirmed == true, page.Items);
            IntelligencePolicy policy = new(contexts, new OperationAuditWriter(), TimeProvider.System);
            IntelligenceSourceView currentSource = (await status.GetSourcesAsync(1, token)).Items.Single();
            IntelligencePolicyUpdate change = new(true, 43_200, 259_200, 16 * 1024 * 1024, 50_000, currentSource.Version);
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(source.Id, change, actor, token));
            Assert.AreEqual(IntelligencePolicyResult.Conflict, await policy.UpdateAsync(source.Id, change, actor, token));
            IntelligenceSourceView afterPolicy = (await status.GetSourcesAsync(1, token)).Items.Single();
            Assert.AreEqual(43_200, afterPolicy.UpdateIntervalSeconds);
            Assert.AreEqual(IntelligencePolicyResult.Invalid, await policy.UpdateAsync(source.Id,
                change with { Version = afterPolicy.Version, MaximumBytes = 67_108_865 }, actor, token));
            IntelligencePolicy invalidAudit = new(contexts, new FailingAudit(), TimeProvider.System);
            await Assert.ThrowsAsync<InvalidOperationException>(() => invalidAudit.UpdateAsync(source.Id, change with { Version = afterPolicy.Version, Enabled = false }, actor, token));
            Assert.IsTrue((await status.GetSourcesAsync(1, token)).Items.Single().Enabled);
            OperationAuditPage policyAudit = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-10), now.AddMinutes(1)), token);
            Assert.Contains(x => x.IntelligencePolicy?.Current.UpdateIntervalSeconds == 43_200, policyAudit.Items);
            IntelligenceRevisionPage? revisions = await status.GetRevisionsAsync(source.Id, 1, token);
            Assert.IsNotNull(revisions);
            Assert.HasCount(3, revisions.Items);
            string currentVersion = await VersionAsync(contexts, token);
            IntelligencePublicationResult[] concurrent = await Task.WhenAll(
                publication.ActivateAsync(source.Id, reduced.Id, first.Id, currentVersion, true, actor, token),
                publication.ActivateAsync(source.Id, reduced.Id, first.Id, currentVersion, true, actor, token));
            Assert.AreSequenceEqual(new[] { IntelligencePublicationResult.Published, IntelligencePublicationResult.Conflict }, concurrent, SequenceOrder.InAnyOrder);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateScheduledAsync(source.Id, first.Id,
                reduced.Id, await VersionAsync(contexts, token), token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                IntelligenceActivationEvent scheduled = await db.IntelligenceActivationEvents.SingleAsync(x => x.Scheduled, token);
                Assert.IsNull(scheduled.ActorId);
                Assert.AreEqual(actor, (await db.IntelligenceActivationEvents.FirstAsync(x => !x.Scheduled, token)).ActorId);
                IntelligenceSource? latest = await db.IntelligenceSources.SingleAsync(token);
                latest.LastSuccessfulCheckAt = DateTimeOffset.UtcNow.AddDays(-4);
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, reduced.Id, first.Id,
                await VersionAsync(contexts, token), true, actor, token));
            IntelligenceSource advisory = new() { Key = "github-reviewed", Enabled = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(advisory); await db.SaveChangesAsync(token); }
            IntelligencePolicyUpdate advisoryPolicy = new(true, 86_400, 259_200, 1_073_741_824, 100_000, Convert.ToBase64String(advisory.Version));
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(advisory.Id, advisoryPolicy, actor, token));
            IntelligenceSourceView advisoryCurrent = (await status.GetSourcesAsync(1, token)).Items.Single(x => x.Id == advisory.Id);
            Assert.IsNotNull(advisoryCurrent.Description);
            Assert.AreEqual("open-source-package-advisories", advisoryCurrent.Description.Category);
            Assert.Contains("excludes unreviewed", advisoryCurrent.Description.Coverage);
            Assert.AreEqual(IntelligencePolicyResult.Invalid, await policy.UpdateAsync(advisory.Id,
                advisoryPolicy with { Version = advisoryCurrent.Version, MaximumRecords = 100_001 }, actor, token));
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(advisory.Id,
                advisoryPolicy with { Version = advisoryCurrent.Version, MaximumBytes = 67_108_864 }, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                string target = db.Database.GetMigrations().Single(x => x.EndsWith("_IntelligenceSources", StringComparison.Ordinal));
                SqlException error = await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(target, token));
                Assert.AreEqual(51000, error.Number);
                Assert.IsGreaterThan(0, await db.IntelligenceActivationEvents.CountAsync(token));
            }
        }, context.CancellationToken);

    private static IntelligenceRevision Revision(Guid sourceId, int count, byte digest) => new()
    {
        SourceId = sourceId, UpstreamVersion = $"v{digest}", ReleasedAt = DateTimeOffset.UtcNow,
        RetrievedAt = DateTimeOffset.UtcNow, Digest = Enumerable.Repeat(digest, 32).ToArray(), Artifact = [digest],
        SchemaVersion = KevCatalogValidator.SchemaRevision, MappingVersion = KevUpdate.MappingVersion,
        LicenseEvidence = KevUpdate.LicenseEvidence, RecordCount = count, Normalized = true
    };

    private static async Task<string> VersionAsync(Factory<SecurityAnalysisDbContext> contexts, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
        return Convert.ToBase64String((await db.IntelligenceActivations.SingleAsync(token)).Version);
    }

    private sealed class Factory<T>(Func<T> create) : IDbContextFactory<T> where T : DbContext
    {
        public T CreateDbContext() => create();
    }

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Injected audit failure");
    }
    private sealed class RecordingAudit : IOperationAuditWriter<OperationAudit>
    {
        public List<OperationAudit> Entries { get; } = [];
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
        { Entries.Add(audit); return Task.CompletedTask; }
    }
    private sealed class DeviceSource(Guid id) : Vigiloom.Security.IDeviceAgentSource
    {
        public Task<DeviceAgentState?> GetAsync(Guid deviceId, CancellationToken token) => Task.FromResult<DeviceAgentState?>(deviceId == id ? new(id, 1, true) : null);
    }
    private sealed class Owner(InventoryOwner value) : IAgentOwnerResolver
    {
        public Task<InventoryOwner?> ResolveAsync(Guid deviceId, CancellationToken token) => Task.FromResult<InventoryOwner?>(deviceId == value.DeviceId ? value : null);
    }
    private sealed class NoSync : IAgentBaselineSyncReader
    {
        public Task<AgentBaselineSyncObservation?> GetAsync(Guid deviceId, CancellationToken token) => Task.FromResult<AgentBaselineSyncObservation?>(null);
    }
    private sealed class Notes(RecordingAudit audit) : IBaselineExceptionReader
    {
        public Task<IReadOnlyList<BaselineExceptionNote>> GetRecentAsync(Guid deviceId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<BaselineExceptionNote>>(audit.Entries.Where(x => x.ResourceId == deviceId && x.Details is BaselineExceptionRecorded)
                .Select(x => { BaselineExceptionRecorded note = (BaselineExceptionRecorded)x.Details; return new BaselineExceptionNote(note.SourceId, note.RevisionId, note.CheckId, note.Reason, x.ActorId, x.OccurredAt); }).ToArray());
    }
}
