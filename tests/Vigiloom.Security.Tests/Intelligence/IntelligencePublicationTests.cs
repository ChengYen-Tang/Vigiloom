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
            var options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            var contexts = new Factory<SecurityAnalysisDbContext>(() => new(options));
            await using (var db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            var stage = new CustomBaselineStage(contexts, TimeProvider.System);
            var baseline = new BaselineSource(contexts, TimeProvider.System);
            var audit = new RecordingAudit();
            var publication = new IntelligencePublication(contexts, audit, TimeProvider.System);
            var actor = Guid.CreateVersion7();
            var check = new BaselineCheck("draft", "SSH permissions", "linux", ["ubuntu:24.04"], BaselineSources.LinuxShadowOperation,
                "/etc/ssh/sshd_config", "0600", "https://example.test/policy", "local");
            var first = await stage.SaveAsync(null, null, check, actor, token);
            Assert.AreEqual(CustomBaselineStageStatus.Staged, first.Status);
            var source = first.SourceId!.Value; var firstRevision = first.RevisionId!.Value;
            var key = $"{BaselineSources.LocalPrefix}{source:D}";
            Assert.AreEqual(BaselineSourceAvailability.NoActiveRevision, (await baseline.GetActiveAsync(key, token)).Availability);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, firstRevision, null, "", false, actor, token));
            var activeFirst = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual("0600", activeFirst.Check!.Expected);
            var device = Guid.CreateVersion7(); var agent = Guid.CreateVersion7();
            var owner = new InventoryOwner(agent, device, 1);
            var inventory = new InventoryConfiguration(contexts, new DeviceSource(device), TimeProvider.System);
            var exceptionAudit = new RecordingAudit();
            var exceptions = new BaselineExceptions(contexts, inventory, baseline, exceptionAudit, TimeProvider.System);
            var reader = new BaselineQuery(contexts, new Owner(owner), inventory, baseline, new NoSync(), new Notes(exceptionAudit), TimeProvider.System);
            async Task RecordAsync(string activationVersion)
            {
                var now = DateTimeOffset.UtcNow;
                var result = new BaselineResult(source, firstRevision, activationVersion, activeFirst.Check.Id, now, "ubuntu:24.04", BaselineOutcome.Fail, "mode 640");
                var batch = new BaselineBatch(BaselineBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [result]);
                await using var db = contexts.CreateDbContext();
                await db.Database.OpenConnectionAsync(token);
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                Assert.IsTrue(await new BaselineWriter().WriteAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), agent, device, 1, batch, now, token));
                await transaction.CommitAsync(token);
            }
            await RecordAsync(activeFirst.ActivationVersion!);
            Assert.IsTrue((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            Assert.AreEqual(BaselineExceptionStatus.Recorded, await exceptions.RecordAsync(device, key, firstRevision, "Temporary exception", actor, token));
            var draft = await stage.ReadDraftAsync(source, firstRevision, token);
            var second = await stage.SaveAsync(source, draft!.SourceVersion, check with { Expected = "0640" }, actor, token);
            Assert.AreEqual(CustomBaselineStageStatus.Staged, second.Status);
            Assert.AreEqual(firstRevision, (await baseline.GetActiveAsync(key, token)).RevisionId);
            var secondRevision = second.RevisionId!.Value;
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, secondRevision, firstRevision, activeFirst.ActivationVersion!, false, actor, token));
            var activeSecond = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual("0640", activeSecond.Check!.Expected);
            var changed = (await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key);
            Assert.IsFalse(changed.Latest!.Current); Assert.AreEqual("0600", changed.Latest.Definition!.Expected);
            Assert.AreEqual("Temporary exception", Assert.ContainsSingle(changed.Notes!).Reason);
            Assert.AreEqual(BaselineExceptionStatus.VersionChanged, await exceptions.RecordAsync(device, key, firstRevision, "Old version", actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source, firstRevision, secondRevision, activeSecond.ActivationVersion!, false, actor, token));
            var restored = await baseline.GetActiveAsync(key, token);
            Assert.AreEqual(firstRevision, restored.RevisionId); Assert.AreEqual("0600", restored.Check!.Expected);
            Assert.AreNotEqual(activeFirst.ActivationVersion, restored.ActivationVersion);
            Assert.IsFalse((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            await RecordAsync(restored.ActivationVersion!);
            Assert.IsTrue((await reader.GetAsync(device, token))!.Checks.Single(x => x.SourceKey == key).Latest!.Current);
            await using var verify = contexts.CreateDbContext();
            var events = await verify.IntelligenceActivationEvents.Where(x => x.SourceId == source).ToArrayAsync(token);
            Assert.HasCount(3, events); Assert.IsTrue(events.All(x => x.ActorId == actor && !x.Scheduled));
            Assert.HasCount(3, audit.Entries); Assert.IsTrue(audit.Entries.All(x => x.ActorId == actor));
        }, context.CancellationToken);

    [TestMethod]
    public Task Revocation_IsAuditedAtomicallyAndInvalidatesActiveSelection() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            var operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            var contexts = new Factory<SecurityAnalysisDbContext>(() => new(securityOptions));
            var operations = new Factory<OperationsDbContext>(() => new(operationOptions));
            await using (var db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (var db = operations.CreateDbContext()) await db.Database.MigrateAsync(token);
            var source = new IntelligenceSource { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            var revision = Revision(source.Id, 1, 1);
            await using (var db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); await db.SaveChangesAsync(token); }
            var actor = Guid.CreateVersion7();
            var publication = new IntelligencePublication(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, revision.Id, null, "", false, actor, token));
            var oldVersion = await VersionAsync(contexts, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => new IntelligenceRevocation(contexts, new FailingAudit(), TimeProvider.System)
                .RevokeAsync(source.Id, revision.Id, actor, token));
            await using (var db = contexts.CreateDbContext()) Assert.IsFalse((await db.IntelligenceRevisions.SingleAsync(token)).Revoked);
            var revocation = new IntelligenceRevocation(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligenceRevocationResult.Revoked, await revocation.RevokeAsync(source.Id, revision.Id, actor, token));
            Assert.AreEqual(IntelligenceRevocationResult.AlreadyRevoked, await revocation.RevokeAsync(source.Id, revision.Id, actor, token));
            Assert.AreNotEqual(oldVersion, await VersionAsync(contexts, token));
            Assert.IsTrue((await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single().ActiveUnavailable);
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, revision.Id, revision.Id,
                await VersionAsync(contexts, token), false, actor, token));
            var now = DateTimeOffset.UtcNow;
            var audit = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-5), now.AddMinutes(1)), token);
            Assert.AreEqual(1, audit.Items.Count(x => x.IntelligenceRevocation?.RevisionId == revision.Id));
        }, context.CancellationToken);

    [TestMethod]
    public Task Selection_AndAuditAreAtomic_AndReductionNeedsConfirmation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            var operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            var contexts = new Factory<SecurityAnalysisDbContext>(() => new SecurityAnalysisDbContext(securityOptions));
            var operations = new Factory<OperationsDbContext>(() => new OperationsDbContext(operationsOptions));
            await using (var db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (var db = operations.CreateDbContext()) await db.Database.MigrateAsync(token);
            var source = new IntelligenceSource { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            var first = Revision(source.Id, 100, 1);
            var reduced = Revision(source.Id, 80, 2);
            var revoked = Revision(source.Id, 90, 3);
            revoked.Revoked = true;
            await using (var db = contexts.CreateDbContext())
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceRevisions.AddRange(first, reduced, revoked);
                await db.SaveChangesAsync(token);
            }
            var actor = Guid.CreateVersion7();
            var status = new IntelligenceStatus(contexts, TimeProvider.System);
            var initial = (await status.GetSourcesAsync(1, token)).Items.Single();
            Assert.IsNotNull(initial.Description);
            Assert.AreEqual("known-exploited-vulnerabilities", initial.Description.Category);
            Assert.AreEqual(KevUpdate.LicenseEvidence, initial.Description.LicenseEvidence);
            Assert.IsNull(initial.ActiveRevisionId);
            Assert.AreEqual("", initial.ActivationVersion);
            var publication = new IntelligencePublication(contexts, new OperationAuditWriter(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, first.Id, null, "", false, actor, token));
            var firstVersion = await VersionAsync(contexts, token);
            Assert.AreEqual(IntelligencePublicationResult.Unchanged, await publication.ActivateAsync(source.Id, first.Id, first.Id, firstVersion, false, actor, token));
            Assert.AreEqual(firstVersion, await VersionAsync(contexts, token));
            Assert.AreEqual(IntelligencePublicationResult.Conflict, await publication.ActivateAsync(source.Id, reduced.Id, null, "", false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publication.ActivateScheduledAsync(source.Id, reduced.Id, first.Id, firstVersion, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, revoked.Id, first.Id, firstVersion, true, actor, token));
            var failing = new IntelligencePublication(contexts, new FailingAudit(), TimeProvider.System);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            await using (var db = contexts.CreateDbContext())
            {
                Assert.AreEqual(first.Id, (await db.IntelligenceActivations.SingleAsync(token)).RevisionId);
                Assert.AreEqual(1, await db.IntelligenceActivationEvents.CountAsync(token));
            }
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            var reducedVersion = await VersionAsync(contexts, token);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, first.Id, reduced.Id, reducedVersion, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Conflict, await publication.ActivateAsync(source.Id, reduced.Id, first.Id, firstVersion, true, actor, token));
            var now = DateTimeOffset.UtcNow;
            var page = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-10), now.AddMinutes(1)), token);
            Assert.HasCount(3, page.Items);
            Assert.IsTrue(page.Items.Any(x => x.IntelligenceRevision?.LargeReductionConfirmed == true));
            var policy = new IntelligencePolicy(contexts, new OperationAuditWriter(), TimeProvider.System);
            var currentSource = (await status.GetSourcesAsync(1, token)).Items.Single();
            var change = new IntelligencePolicyUpdate(true, 43_200, 259_200, 16 * 1024 * 1024, 50_000, currentSource.Version);
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(source.Id, change, actor, token));
            Assert.AreEqual(IntelligencePolicyResult.Conflict, await policy.UpdateAsync(source.Id, change, actor, token));
            var afterPolicy = (await status.GetSourcesAsync(1, token)).Items.Single();
            Assert.AreEqual(43_200, afterPolicy.UpdateIntervalSeconds);
            Assert.AreEqual(IntelligencePolicyResult.Invalid, await policy.UpdateAsync(source.Id,
                change with { Version = afterPolicy.Version, MaximumBytes = 67_108_865 }, actor, token));
            var invalidAudit = new IntelligencePolicy(contexts, new FailingAudit(), TimeProvider.System);
            await Assert.ThrowsAsync<InvalidOperationException>(() => invalidAudit.UpdateAsync(source.Id, change with { Version = afterPolicy.Version, Enabled = false }, actor, token));
            Assert.IsTrue((await status.GetSourcesAsync(1, token)).Items.Single().Enabled);
            var policyAudit = await new OperationAuditQueryService(operations).QueryIntelligenceAsync(new OperationAuditQuery(now.AddMinutes(-10), now.AddMinutes(1)), token);
            Assert.IsTrue(policyAudit.Items.Any(x => x.IntelligencePolicy?.Current.UpdateIntervalSeconds == 43_200));
            var revisions = await status.GetRevisionsAsync(source.Id, 1, token);
            Assert.IsNotNull(revisions);
            Assert.HasCount(3, revisions.Items);
            var currentVersion = await VersionAsync(contexts, token);
            var concurrent = await Task.WhenAll(
                publication.ActivateAsync(source.Id, reduced.Id, first.Id, currentVersion, true, actor, token),
                publication.ActivateAsync(source.Id, reduced.Id, first.Id, currentVersion, true, actor, token));
            CollectionAssert.AreEquivalent(new[] { IntelligencePublicationResult.Published, IntelligencePublicationResult.Conflict }, concurrent);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateScheduledAsync(source.Id, first.Id,
                reduced.Id, await VersionAsync(contexts, token), token));
            await using (var db = contexts.CreateDbContext())
            {
                var scheduled = await db.IntelligenceActivationEvents.SingleAsync(x => x.Scheduled, token);
                Assert.IsNull(scheduled.ActorId);
                Assert.AreEqual(actor, (await db.IntelligenceActivationEvents.FirstAsync(x => !x.Scheduled, token)).ActorId);
                var latest = await db.IntelligenceSources.SingleAsync(token);
                latest.LastSuccessfulCheckAt = DateTimeOffset.UtcNow.AddDays(-4);
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, reduced.Id, first.Id,
                await VersionAsync(contexts, token), true, actor, token));
            var advisory = new IntelligenceSource { Key = "github-reviewed", Enabled = true };
            await using (var db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(advisory); await db.SaveChangesAsync(token); }
            var advisoryPolicy = new IntelligencePolicyUpdate(true, 86_400, 259_200, 1_073_741_824, 100_000, Convert.ToBase64String(advisory.Version));
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(advisory.Id, advisoryPolicy, actor, token));
            var advisoryCurrent = (await status.GetSourcesAsync(1, token)).Items.Single(x => x.Id == advisory.Id);
            Assert.IsNotNull(advisoryCurrent.Description);
            Assert.AreEqual("open-source-package-advisories", advisoryCurrent.Description.Category);
            Assert.Contains("excludes unreviewed", advisoryCurrent.Description.Coverage);
            Assert.AreEqual(IntelligencePolicyResult.Invalid, await policy.UpdateAsync(advisory.Id,
                advisoryPolicy with { Version = advisoryCurrent.Version, MaximumRecords = 100_001 }, actor, token));
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(advisory.Id,
                advisoryPolicy with { Version = advisoryCurrent.Version, MaximumBytes = 67_108_864 }, actor, token));
            await using (var db = contexts.CreateDbContext())
            {
                var target = db.Database.GetMigrations().Single(x => x.EndsWith("_IntelligenceSources", StringComparison.Ordinal));
                var error = await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(target, token));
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
        await using var db = contexts.CreateDbContext();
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
                .Select(x => { var note = (BaselineExceptionRecorded)x.Details; return new BaselineExceptionNote(note.SourceId, note.RevisionId, note.CheckId, note.Reason, x.ActorId, x.OccurredAt); }).ToArray());
    }
}
