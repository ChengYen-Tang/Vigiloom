using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Security.Application.Retention;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Domain.Baseline;
using Vigiloom.Security.Domain.Vulnerabilities;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;

namespace Vigiloom.Security.Tests.Retention;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AdvisoryStagingRetentionTests(TestContext context)
{
    [TestMethod]
    public Task Cleanup_ReclaimsCompletedReconciliationButKeepsReferencedAndActivePages() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "current", RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = AdvisoryRevisionBuilder.SchemaVersion,
                MappingVersion = AdvisoryRevisionBuilder.MappingVersion, LicenseEvidence = AdvisoryRevisionBuilder.LicenseEvidence,
                RecordCount = 1, Normalized = true };
            AdvisoryImport Import(int phase) => new() { SourceId = source.Id, SourceVersion = new byte[8], WindowStart = new(2025, 1, 1),
                WindowEnd = new(2025, 1, 2), Phase = phase, ReconciliationPhase = 3, StartedAt = now,
                ResultRevisionId = phase == 4 ? revision.Id : null };
            AdvisoryImport complete = Import(4); AdvisoryImport active = Import(3);
            db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); db.AdvisoryImports.AddRange(complete, active);
            await db.SaveChangesAsync(token);
            AdvisoryImportPage Page(Guid id, int number) => new() { ImportId = id, Number = number, Phase = 1,
                Reconciliation = true, Digest = new byte[32], Payload = [1] };
            AdvisoryImportPage unused = Page(complete.Id, 1); AdvisoryImportPage shared = Page(complete.Id, 2); AdvisoryImportPage pending = Page(active.Id, 1);
            db.AdvisoryImportPages.AddRange(unused, shared, pending); await db.SaveChangesAsync(token);
            AdvisoryImportEntry Entry(AdvisoryImportPage page, string id, bool reconciliation) => new() { ImportId = page.ImportId,
                PageRowId = page.RowId, AdvisoryId = id, Reconciliation = reconciliation, Digest = new byte[32], UpdatedAt = now };
            AdvisoryImportEntry kept = Entry(shared, "GHSA-0000-0000-0001", false);
            AdvisoryImportEntry discard = Entry(unused, "GHSA-0000-0000-0002", true);
            AdvisoryImportEntry discardShared = Entry(shared, "GHSA-0000-0000-0003", true);
            AdvisoryImportEntry keepPending = Entry(pending, "GHSA-0000-0000-0004", true);
            db.AdvisoryImportEntries.AddRange(kept, discard, discardShared, keepPending); await db.SaveChangesAsync(token);
            db.AdvisoryRevisionEntries.Add(new AdvisoryRevisionEntry { RevisionId = revision.Id, EntryRowId = kept.RowId, AdvisoryId = kept.AdvisoryId });
            await db.SaveChangesAsync(token);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            SecurityAuditRetention retention = new();
            DateTimeOffset cutoff = now.AddDays(-365);
            Assert.AreEqual(3L, await retention.CountAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), cutoff, token));
            Assert.AreEqual(3, await retention.DeleteBatchAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), cutoff, 10, token));
            await tx.CommitAsync(token);
            db.ChangeTracker.Clear();
            Assert.IsTrue(await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Id, revision.Id, token));
            Assert.AreEqual(2, await db.AdvisoryImportPages.CountAsync(token));
            Assert.IsTrue(await db.AdvisoryImportPages.AnyAsync(x => x.RowId == shared.RowId, token));
            Assert.IsTrue(await db.AdvisoryImportPages.AnyAsync(x => x.RowId == pending.RowId, token));
            Assert.IsTrue(await db.AdvisoryImportEntries.AnyAsync(x => x.RowId == kept.RowId, token));
            Assert.IsTrue(await db.AdvisoryImportEntries.AnyAsync(x => x.RowId == keepPending.RowId, token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_PreservesAdvisoryProvenanceAndPublishedWithdrawals() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
        IntelligenceRevision Revision(int day, byte value, int count) => new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = AdvisoryRevisionBuilder.SchemaVersion, MappingVersion = AdvisoryRevisionBuilder.MappingVersion, LicenseEvidence = AdvisoryRevisionBuilder.LicenseEvidence, RecordCount = count, Normalized = true };
        IntelligenceRevision current = Revision(-1, 1, 1); IntelligenceRevision previous = Revision(-40, 2, 1); IntelligenceRevision old = Revision(-80, 3, 2); IntelligenceRevision origin = Revision(-90, 4, 1);
        AdvisoryImport Import(IntelligenceRevision result) => new() { SourceId = source.Id, SourceVersion = new byte[8], WindowStart = new(2025, 1, 1), WindowEnd = new(2025, 1, 2), Phase = 4, ReconciliationPhase = 3, StartedAt = now.AddDays(-100), ResultRevisionId = result.Id };
        AdvisoryImport currentImport = Import(current); AdvisoryImport previousImport = Import(previous); AdvisoryImport oldImport = Import(old); AdvisoryImport originImport = Import(origin);
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, previous, old, origin);
        db.AdvisoryImports.AddRange(currentImport, previousImport, oldImport, originImport);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = old.Id, OccurredAt = now.AddDays(-70), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-30), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        await db.SaveChangesAsync(token);
        AdvisoryImportPage Page(AdvisoryImport import, int number) => new() { ImportId = import.Id, Number = number, Phase = 1, Digest = new byte[32], Payload = [1] };
        AdvisoryImportPage ordinaryPage = Page(oldImport, 1); AdvisoryImportPage withdrawnPage = Page(oldImport, 2); AdvisoryImportPage previousPage = Page(previousImport, 1); AdvisoryImportPage originPage = Page(originImport, 1);
        db.AdvisoryImportPages.AddRange(ordinaryPage, withdrawnPage, previousPage, originPage); await db.SaveChangesAsync(token);
        AdvisoryImportEntry Entry(AdvisoryImportPage page, string id, bool withdrawn = false) => new() { ImportId = page.ImportId, PageRowId = page.RowId, AdvisoryId = id, Digest = new byte[32], UpdatedAt = now.AddDays(-70), WithdrawnAt = withdrawn ? now.AddDays(-60) : null };
        AdvisoryImportEntry ordinary = Entry(ordinaryPage, "GHSA-0000-0000-0001"); AdvisoryImportEntry withdrawn = Entry(withdrawnPage, "GHSA-0000-0000-0002", true); AdvisoryImportEntry prevEntry = Entry(previousPage, "GHSA-0000-0000-0003"); AdvisoryImportEntry shared = Entry(originPage, "GHSA-0000-0000-0004");
        db.AdvisoryImportEntries.AddRange(ordinary, withdrawn, prevEntry, shared); await db.SaveChangesAsync(token);
        AdvisoryRevisionEntry Member(IntelligenceRevision revision, AdvisoryImportEntry entry) => new() { RevisionId = revision.Id, EntryRowId = entry.RowId, AdvisoryId = entry.AdvisoryId };
        db.AdvisoryRevisionEntries.AddRange(Member(old, ordinary), Member(old, withdrawn), Member(previous, prevEntry), Member(origin, shared), Member(current, shared));
        await db.SaveChangesAsync(token);
        Assert.IsTrue(await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Id, previous.Id, token));
        Assert.IsTrue(await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Id, current.Id, token));
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = tx.GetDbTransaction(); DateTimeOffset cutoff = now.AddDays(-30);
        Assert.AreEqual(4L, await retention.CountAsync(connection, sqlTransaction, cutoff, token));
        Assert.AreEqual(4, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 10, token));
        await tx.CommitAsync(token); db.ChangeTracker.Clear();
        Assert.IsNotNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == old.Id, token)).ContentPurgedAt);
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == origin.Id, token)).ContentPurgedAt);
        Assert.AreEqual(withdrawn.AdvisoryId, (await db.AdvisoryRevisionEntries.SingleAsync(x => x.RevisionId == old.Id, token)).AdvisoryId);
        Assert.IsTrue(await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Id, current.Id, token));
        Assert.IsTrue(await AdvisoryRevisionEligibility.IsPublishableAsync(db, source.Id, previous.Id, token));
        Assert.AreEqual(3, await db.AdvisoryImportEntries.CountAsync(token));
        Assert.AreEqual(3, await db.AdvisoryImportPages.CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_RemovesFinishedUnreferencedStagingInBatches() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "github-reviewed" };
            IntelligenceRevision revision = new() { SourceId = source.Id, UpstreamVersion = "1", RetrievedAt = now, Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", Normalized = true };
            AdvisoryImport Import(int phase) => new() { SourceId = source.Id, SourceVersion = new byte[8], WindowStart = new(2025, 1, 1), WindowEnd = new(2025, 1, 2), Phase = phase, StartedAt = now.AddDays(-40) };
            AdvisoryImport abandoned = Import(5); AdvisoryImport completed = Import(4); AdvisoryImport active = Import(2);
            db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision);
            db.AdvisoryImports.AddRange(abandoned, completed, active);
            await db.SaveChangesAsync(token);
            AdvisoryImportPage Page(Guid id, int number) => new() { ImportId = id, Number = number, Phase = 1, Digest = new byte[32], Payload = [1] };
            AdvisoryImportPage unused = Page(abandoned.Id, 1); AdvisoryImportPage referenced = Page(abandoned.Id, 2); AdvisoryImportPage retained = Page(completed.Id, 1); AdvisoryImportPage inProgress = Page(active.Id, 1);
            db.AdvisoryImportPages.AddRange(unused, referenced, retained, inProgress);
            await db.SaveChangesAsync(token);
            AdvisoryImportEntry Entry(AdvisoryImportPage page, string id) => new() { ImportId = page.ImportId, PageRowId = page.RowId, AdvisoryId = id, Digest = new byte[32], UpdatedAt = now };
            AdvisoryImportEntry unreferencedEntry = Entry(unused, "GHSA-0000-0000-0001");
            AdvisoryImportEntry referencedEntry = Entry(referenced, "GHSA-0000-0000-0002");
            db.AdvisoryImportEntries.AddRange(unreferencedEntry, referencedEntry, Entry(retained, "GHSA-0000-0000-0003"), Entry(inProgress, "GHSA-0000-0000-0004"));
            await db.SaveChangesAsync(token);
            db.AdvisoryRevisionEntries.Add(new AdvisoryRevisionEntry { RevisionId = revision.Id, EntryRowId = referencedEntry.RowId, AdvisoryId = referencedEntry.AdvisoryId });
            await db.SaveChangesAsync(token);
            Guid agentId = Guid.CreateVersion7(); Guid deviceId = Guid.CreateVersion7(); DateTimeOffset old = now.AddDays(-40); DateTimeOffset recent = now.AddDays(-5);
            await db.Database.ExecuteSqlAsync($"INSERT INTO security.InventoryChanges (AgentId, DeviceId, Source, Generation, ObservedAt, RecordedAt, Kind, [Key], AfterJson) VALUES ({agentId}, {deviceId}, {1}, {1}, {old}, {old}, {1}, {"old"}, {"{}"}), ({agentId}, {deviceId}, {1}, {1}, {recent}, {recent}, {1}, {"recent"}, {"{}"})", token);
            db.IntegrityChanges.AddRange(
                new Vigiloom.Security.Domain.Integrity.IntegrityChangeRecord { AgentId = agentId, DeviceId = deviceId, ScopeId = Guid.CreateVersion7(), ScopeRevision = 1, Generation = 1, ObservedAt = old, RecordedAt = old, Kind = 1, Key = "old", AfterJson = "{}" },
                new Vigiloom.Security.Domain.Integrity.IntegrityChangeRecord { AgentId = agentId, DeviceId = deviceId, ScopeId = Guid.CreateVersion7(), ScopeRevision = 1, Generation = 1, ObservedAt = recent, RecordedAt = recent, Kind = 1, Key = "recent", AfterJson = "{}" });
            await db.SaveChangesAsync(token);
            Guid currentRun = Guid.CreateVersion7();
            VulnerabilityFinding finding = new() { DeviceId = deviceId, SourceId = source.Id, IdentityHash = new byte[32], PackageKey = "package", AdvisoryId = "advisory", FirstEvaluatedAt = old, LastEvaluatedAt = old, LastRevisionId = revision.Id, LastRunId = currentRun };
            finding.LastEvidenceRunId = currentRun;
            finding.LastRunId = Guid.CreateVersion7();
            db.VulnerabilityFindings.Add(finding);
            VulnerabilityEvaluation Evaluation(Guid run, DateTimeOffset time) => new() { RunId = run, FindingId = finding.Id, SourceId = source.Id, RevisionId = revision.Id, AgentId = agentId, HostSnapshotId = Guid.CreateVersion7(), EvaluatedAt = time, MatcherVersion = "windows-test", Ecosystem = "Windows", Architecture = "x64" };
            db.VulnerabilityEvaluations.AddRange(Evaluation(Guid.CreateVersion7(), old), Evaluation(currentRun, old), Evaluation(Guid.CreateVersion7(), recent));
            BaselineObservation Observation(DateTimeOffset time, string activation) => new() { AgentId = agentId, DeviceId = deviceId, BatchId = Guid.CreateVersion7(), SourceId = source.Id, RevisionId = revision.Id, ActivationVersion = activation, CheckId = "check", ObservedAt = time, ReceivedAt = time, OperatingSystem = "Windows" };
            db.BaselineObservations.AddRange(Observation(old.AddDays(-1), "one"), Observation(old, "one"), Observation(old, "ONE"), Observation(old, "two"), Observation(recent, "three"));
            await db.SaveChangesAsync(token);

            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            SecurityAuditRetention retention = new();
            System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction(); DateTimeOffset cutoff = now.AddDays(-30);
            Assert.AreEqual(8L, await retention.CountAsync(connection, sqlTransaction, cutoff, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 1, token));
            Assert.AreEqual(0L, await retention.CountAsync(connection, sqlTransaction, cutoff, token));
            await transaction.CommitAsync(token);

            Assert.AreEqual(2, await db.AdvisoryImportPages.AsNoTracking().CountAsync(token));
            Assert.AreEqual(2, await db.AdvisoryImportEntries.AsNoTracking().CountAsync(token));
            Assert.IsTrue(await db.AdvisoryImportEntries.AsNoTracking().AnyAsync(x => x.RowId == referencedEntry.RowId, token));
            Assert.IsTrue(await db.IntelligenceRevisions.AsNoTracking().AnyAsync(x => x.Id == revision.Id, token));
            Assert.AreEqual(3, await db.AdvisoryImports.AsNoTracking().CountAsync(token));
            Assert.AreEqual("recent", (await db.InventoryChanges.AsNoTracking().SingleAsync(token)).Key);
            Assert.AreEqual("recent", (await db.IntegrityChanges.AsNoTracking().SingleAsync(token)).Key);
            Assert.AreEqual(2, await db.VulnerabilityEvaluations.AsNoTracking().CountAsync(token));
            Assert.IsTrue(await db.VulnerabilityEvaluations.AsNoTracking().AnyAsync(x => x.RunId == currentRun, token));
            Assert.AreEqual(4, await db.BaselineObservations.AsNoTracking().CountAsync(token));
        }, context.CancellationToken);
}
