using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.IO.Compression;
using System.Security.Cryptography;
using Vigiloom.Security.Application.Intelligence.SignatureBase;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Application.Retention;
using Vigiloom.Security.Domain.Detection;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;

namespace Vigiloom.Security.Tests.Retention;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RepositoryContentRetentionTests(TestContext context)
{
    [TestMethod]
    public Task Cleanup_WaitsForUbuntuRefreshBeforeRemovingSharedDocuments() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options); ContextFactory factory = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "ubuntu-osv", Enabled = true };
        IntelligenceRevision Revision(int day, byte value) => new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = UbuntuRevisionStage.SchemaVersion, MappingVersion = UbuntuRevisionStage.MappingVersion, LicenseEvidence = UbuntuRevisionStage.LicenseEvidence, RecordCount = 1, Normalized = true };
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision old = Revision(-80, 2); byte[] digest = Enumerable.Repeat((byte)7, 32).ToArray();
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, old);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.UbuntuDocuments.Add(new UbuntuDocument { Digest = digest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1234", Compressed = [1], OriginalLength = 1, ModifiedAt = now.AddDays(-60) });
        db.UbuntuScopes.AddRange(Enumerable.Range(0, 600).Select(i => new UbuntuScope { Digest = digest, MappingVersion = UbuntuRevisionStage.MappingVersion, Ecosystem = "Ubuntu:24.04:LTS", SourcePackage = $"package-{i}" }));
        db.UbuntuRevisionDocuments.Add(new UbuntuRevisionDocument { RevisionId = old.Id, Digest = digest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1234" });
        await db.SaveChangesAsync(token);
        await using (IntelligenceRefreshLease? lease = await IntelligenceRefreshLease.TryAcquireAsync(factory, source.Id, token))
        {
            Assert.IsNotNull(lease);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            SecurityAuditRetention retention = new();
            Assert.AreEqual(1, await retention.DeleteBatchAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), now.AddDays(-30), 10, token));
            await tx.CommitAsync(token);
            Assert.AreEqual(1, await db.UbuntuRevisionDocuments.CountAsync(token));
        }
        await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
        {
            SecurityAuditRetention retention = new();
            Assert.AreEqual(603L, await retention.CountAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), now.AddDays(-30), token));
            Assert.AreEqual(603, await retention.DeleteBatchAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), now.AddDays(-30), 10, token));
            await tx.CommitAsync(token);
        }
        Assert.AreEqual(0, await db.UbuntuRevisionDocuments.CountAsync(token));
        Assert.AreEqual(0, await db.UbuntuDocuments.CountAsync(token));
        Assert.AreEqual(0, await db.UbuntuScopes.CountAsync(token));
    }, context.CancellationToken);

    private sealed class ContextFactory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    [TestMethod]
    public Task Cleanup_UbuntuPreservesPublishedWithdrawalsAndSharedDocuments() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "ubuntu-osv", Enabled = true };
        IntelligenceRevision Revision(int day, byte value, int count) => new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = UbuntuRevisionStage.SchemaVersion, MappingVersion = UbuntuRevisionStage.MappingVersion, LicenseEvidence = UbuntuRevisionStage.LicenseEvidence, RecordCount = count, Normalized = true };
        IntelligenceRevision current = Revision(-1, 1, 1); IntelligenceRevision previous = Revision(-40, 2, 1); IntelligenceRevision old = Revision(-80, 3, 2);
        byte[] sharedDigest = Enumerable.Repeat((byte)7, 32).ToArray(); byte[] withdrawnDigest = Enumerable.Repeat((byte)8, 32).ToArray();
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, previous, old);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = old.Id, OccurredAt = now.AddDays(-70), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-30), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        db.UbuntuDocuments.AddRange(new UbuntuDocument { Digest = sharedDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1000", Compressed = [1], OriginalLength = 1, ModifiedAt = now.AddDays(-70) }, new UbuntuDocument { Digest = withdrawnDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-2000", Compressed = [1], OriginalLength = 1, ModifiedAt = now.AddDays(-70), WithdrawnAt = now.AddDays(-60) });
        foreach (Guid id in new[] { current.Id, previous.Id, old.Id }) db.UbuntuRevisionDocuments.Add(new UbuntuRevisionDocument { RevisionId = id, Digest = sharedDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1000" });
        db.UbuntuRevisionDocuments.Add(new UbuntuRevisionDocument { RevisionId = old.Id, Digest = withdrawnDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-2000" });
        await db.SaveChangesAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        Assert.AreEqual(3L, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-20), token));
        Assert.AreEqual(3, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-20), 10, token));
        await transaction.CommitAsync(token); db.ChangeTracker.Clear();
        Assert.IsNotNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == old.Id, token)).ContentPurgedAt);
        Assert.AreEqual("CVE-2026-2000", (await db.UbuntuRevisionDocuments.SingleAsync(x => x.RevisionId == old.Id, token)).AdvisoryId);
        Assert.AreEqual(2, await db.UbuntuDocuments.CountAsync(token));
        Assert.IsTrue(await UbuntuRevisionEligibility.IsPublishableAsync(db, source.Id, previous.Id, now, token));
    }, context.CancellationToken);

    [TestMethod]
    [DataRow("ubuntu-osv")]
    [DataRow("msrc-cvrf")]
    public Task Cleanup_RemovesOldArchiveButKeepsSharedDocuments(string sourceKey) => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = sourceKey, Enabled = true };
        IntelligenceRevision Revision(int day, byte value) => new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = sourceKey == "ubuntu-osv" ? UbuntuRevisionStage.SchemaVersion : MsrcSnapshotStage.Schema, MappingVersion = sourceKey == "ubuntu-osv" ? UbuntuRevisionStage.MappingVersion : MsrcSnapshotStage.Mapping, LicenseEvidence = sourceKey == "ubuntu-osv" ? UbuntuRevisionStage.LicenseEvidence : MsrcRefresh.LicenseEvidence, RecordCount = 1, Normalized = true };
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision old = Revision(-80, 2); byte[] documentDigest = Enumerable.Repeat((byte)7, 32).ToArray();
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, old);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        if (sourceKey == "ubuntu-osv")
        {
            db.UbuntuDocuments.Add(new UbuntuDocument { Digest = documentDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1234", Compressed = [1], OriginalLength = 1, ModifiedAt = now.AddDays(-60), WithdrawnAt = now.AddDays(-50) });
            db.UbuntuRevisionDocuments.Add(new UbuntuRevisionDocument { RevisionId = old.Id, Digest = documentDigest, MappingVersion = UbuntuRevisionStage.MappingVersion, AdvisoryId = "CVE-2026-1234" });
        }
        else
        {
            db.MsrcArtifacts.Add(new MsrcArtifact { Digest = documentDigest, Content = [1], IndexedCveCount = 0 });
            db.MsrcDocuments.Add(new Vigiloom.Security.Domain.Intelligence.MsrcDocument { RevisionId = old.Id, Digest = documentDigest, DocumentId = "2026-Jan", ModifiedAt = now.AddDays(-60) });
            db.MsrcDocuments.Add(new Vigiloom.Security.Domain.Intelligence.MsrcDocument { RevisionId = current.Id, Digest = documentDigest, DocumentId = "2026-Jan", ModifiedAt = now.AddDays(-60) });
        }
        await db.SaveChangesAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        int expected = sourceKey == "ubuntu-osv" ? 1 : 3;
        Assert.AreEqual((long)expected, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-30), token));
        Assert.AreEqual(expected, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-30), 10, token));
        await transaction.CommitAsync(token); db.ChangeTracker.Clear();
        IntelligenceRevision retained = await db.IntelligenceRevisions.SingleAsync(x => x.Id == old.Id, token);
        Assert.IsEmpty(retained.Artifact);
        if (sourceKey == "ubuntu-osv")
        {
            Assert.IsTrue(retained.Normalized); Assert.IsNull(retained.ContentPurgedAt);
            Assert.IsTrue(await UbuntuRevisionEligibility.IsPublishableAsync(db, source.Id, old.Id, now, token));
            Assert.IsNotNull((await db.UbuntuDocuments.SingleAsync(token)).WithdrawnAt);
            Assert.AreEqual(1, await db.UbuntuRevisionDocuments.CountAsync(token));
        }
        else
        {
            Assert.IsFalse(retained.Normalized); Assert.IsNotNull(retained.ContentPurgedAt);
            Assert.IsTrue(await MsrcRevisionEligibility.IsPublishableAsync(db, source.Id, current.Id, token));
            Assert.AreEqual(1, await db.MsrcArtifacts.CountAsync(token));
            Assert.AreEqual(1, await db.MsrcDocuments.CountAsync(token));
        }
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_KeepsCurrentAndPreviousDebianCatalogs() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "debian-security", Enabled = true, LastSuccessfulCheckAt = now.AddDays(-30) };
        IntelligenceRevision Revision(int day, byte value) { byte[] artifact = [value]; return new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = SHA256.HashData(artifact), Artifact = artifact, SchemaVersion = DebianRevisionStage.SchemaVersion, MappingVersion = DebianRevisionStage.MappingVersion, LicenseEvidence = DebianRefresh.LicenseEvidence, RecordCount = 1, Normalized = true }; }
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision previous = Revision(-50, 2); IntelligenceRevision unused = Revision(-80, 3);
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, previous, unused);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-40), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        db.DebianAdvisories.AddRange(new DebianAdvisory { RevisionId = previous.Id, SourcePackage = "openssl", AdvisoryId = "CVE-2026-1234", Release = "bookworm" }, new DebianAdvisory { RevisionId = unused.Id, SourcePackage = "openssl", AdvisoryId = "CVE-2026-1234", Release = "bookworm" });
        await db.SaveChangesAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        Assert.AreEqual(2L, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-30), token));
        Assert.AreEqual(2, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-30), 10, token));
        await transaction.CommitAsync(token); db.ChangeTracker.Clear();
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == previous.Id, token)).ContentPurgedAt);
        IntelligenceRevision removed = await db.IntelligenceRevisions.SingleAsync(x => x.Id == unused.Id, token);
        Assert.IsNotNull(removed.ContentPurgedAt); Assert.IsEmpty(removed.Artifact);
        Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_KeepsPreviousEpssEvenWhenSourceIsStale() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "first-epss", Enabled = true, LastSuccessfulCheckAt = now.AddDays(-30) };
        IntelligenceRevision Revision(int day, byte value) { byte[] artifact = Enumerable.Repeat(value, 20).ToArray(); return new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), ReleasedAt = now.AddDays(day), Digest = SHA256.HashData(artifact), Artifact = artifact, SchemaVersion = EpssSnapshotStage.Schema, MappingVersion = EpssSnapshotStage.Mapping, LicenseEvidence = EpssRefresh.LicenseEvidence, RecordCount = 1, Normalized = true }; }
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision previous = Revision(-50, 2); IntelligenceRevision unused = Revision(-80, 3);
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, previous, unused);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-40), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        db.EpssScores.AddRange(new EpssScoreRecord { RevisionId = previous.Id, Cve = "CVE-2026-1234", Probability = 0.1m, Percentile = 0.2m }, new EpssScoreRecord { RevisionId = unused.Id, Cve = "CVE-2026-1234", Probability = 0.1m, Percentile = 0.2m });
        await db.SaveChangesAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        Assert.AreEqual(2L, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-30), token));
        Assert.AreEqual(2, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-30), 10, token));
        await transaction.CommitAsync(token); db.ChangeTracker.Clear();
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == previous.Id, token)).ContentPurgedAt);
        IntelligenceRevision removed = await db.IntelligenceRevisions.SingleAsync(x => x.Id == unused.Id, token);
        Assert.IsNotNull(removed.ContentPurgedAt); Assert.IsEmpty(removed.Artifact);
        Assert.AreEqual(1, await db.EpssScores.CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_KeepsCurrentPreviousAndOfflineKevCatalogs() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = now.AddDays(-30) };
        IntelligenceRevision Revision(int day, byte value) => new() { SourceId = source.Id, UpstreamVersion = value.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = KevCatalogValidator.SchemaRevision, MappingVersion = KevUpdate.MappingVersion, LicenseEvidence = KevUpdate.LicenseEvidence, Normalized = true };
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision previous = Revision(-50, 2); IntelligenceRevision unused = Revision(-80, 3); IntelligenceRevision offline = Revision(-90, 4);
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, previous, unused, offline);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-40), Scheduled = true }, new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        db.OfflineImports.Add(new OfflineImport { SourceId = source.Id, RevisionId = offline.Id, ActorId = Guid.CreateVersion7(), ImportedAt = now });
        db.KevRecords.Add(new KevRecord { RevisionId = unused.Id, CveId = "CVE-2026-1234", VendorProject = "Vendor", Product = "Product", VulnerabilityName = "Test", Description = "Test", RequiredAction = "Update" });
        await db.SaveChangesAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        Assert.AreEqual(2L, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-30), token));
        Assert.AreEqual(2, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-30), 10, token));
        await transaction.CommitAsync(token); db.ChangeTracker.Clear();
        IntelligenceRevision removed = await db.IntelligenceRevisions.SingleAsync(x => x.Id == unused.Id, token);
        Assert.IsNotNull(removed.ContentPurgedAt); Assert.IsEmpty(removed.Artifact);
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == previous.Id, token)).ContentPurgedAt);
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == offline.Id, token)).ContentPurgedAt);
        Assert.AreEqual(0, await db.KevRecords.CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_SkipsUnusablePriorAndPreservesEarlierUsableRevision() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow; IntelligenceSource source = new() { Key = "signature-base", Enabled = true };
        IntelligenceRevision Revision(int day, byte value) { byte[] artifact = [value]; return new() { SourceId = source.Id, UpstreamVersion = new string((char)('a' + value), 40), RetrievedAt = now.AddDays(day), Digest = SHA256.HashData(artifact), Artifact = artifact, SchemaVersion = SignatureRefresh.SchemaVersion, MappingVersion = SignatureRefresh.MappingVersion, LicenseEvidence = SignatureRefresh.LicenseEvidence, RecordCount = 4, Normalized = true }; }
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision invalid = Revision(-40, 2); IntelligenceRevision usable = Revision(-50, 3); IntelligenceRevision unused = Revision(-80, 4);
        db.IntelligenceSources.Add(source); db.IntelligenceRevisions.AddRange(current, invalid, usable, unused);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(
            new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = usable.Id, OccurredAt = now.AddDays(-45), Scheduled = true },
            new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = invalid.Id, PreviousRevisionId = usable.Id, OccurredAt = now.AddDays(-35), Scheduled = true },
            new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = invalid.Id, OccurredAt = now, Scheduled = true });
        foreach ((string path, string fixture, int kind, bool compressed) in new[] { ("LICENSE", "LICENSE", 2, false), ("README.md", "README.md", 2, false), (IocSourceEligibility.HashPath, "hash-iocs.txt.gz", 0, true), (IocSourceEligibility.C2Path, "c2-iocs.txt.gz", 0, true) })
        {
            using Stream input = GetType().Assembly.GetManifestResourceStream($"Vigiloom.Security.Tests.Intelligence.Fixtures.SignatureBase.{fixture}")!;
            using MemoryStream output = new();
            if (compressed) { using GZipStream gzip = new(input, CompressionMode.Decompress); await gzip.CopyToAsync(output, token); }
            else await input.CopyToAsync(output, token);
            byte[] bytes = output.ToArray(); db.SignatureFiles.Add(new SignatureFile { RevisionId = usable.Id, Path = path, Kind = kind, Content = bytes, Digest = SHA256.HashData(bytes) });
        }
        db.SignatureFiles.Add(new SignatureFile { RevisionId = unused.Id, Path = "unused", Kind = 0, Content = [1], Digest = new byte[32] });
        await db.SaveChangesAsync(token);
        Assert.IsTrue(await IocSourceEligibility.IsEligibleAsync(db, source.Id, usable.Id, token));
        Assert.IsFalse(await IocSourceEligibility.IsEligibleAsync(db, source.Id, invalid.Id, token));
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction();
        Assert.AreEqual(3L, await retention.CountAsync(connection, sqlTransaction, now.AddDays(-30), token));
        Assert.AreEqual(3, await retention.DeleteBatchAsync(connection, sqlTransaction, now.AddDays(-30), 10, token));
        await transaction.CommitAsync(token);
        db.ChangeTracker.Clear();
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == usable.Id, token)).ContentPurgedAt);
        Assert.IsNotNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == unused.Id, token)).ContentPurgedAt);
    }, context.CancellationToken);

    [TestMethod]
    public Task Cleanup_PreservesCurrentPreviousAndReferencedVersions() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        await using SecurityAnalysisDbContext db = new(options);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IntelligenceSource? source = new() { Key = "signature-base", Enabled = true };
        IntelligenceRevision Revision(int day, byte digest) => new() { SourceId = source.Id, UpstreamVersion = digest.ToString(), RetrievedAt = now.AddDays(day), Digest = Enumerable.Repeat(digest, 32).ToArray(), Artifact = [digest], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", Normalized = true };
        IntelligenceRevision current = Revision(-1, 1); IntelligenceRevision previous = Revision(-60, 2); IntelligenceRevision unused = Revision(-80, 3); IntelligenceRevision evidence = Revision(-90, 4); IntelligenceRevision unusedSecond = Revision(-100, 5);
        source.LastObservedRevisionId = previous.Id;
        db.IntelligenceSources.Add(source);
        db.IntelligenceRevisions.AddRange(current, previous, unused, evidence, unusedSecond);
        db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = current.Id, ActivatedAt = now });
        db.IntelligenceActivationEvents.AddRange(
            new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = previous.Id, OccurredAt = now.AddDays(-50), Scheduled = true },
            new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = current.Id, PreviousRevisionId = previous.Id, OccurredAt = now, Scheduled = true });
        db.IocDetections.Add(new IocDetection { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(), MessageId = Guid.CreateVersion7(), SourceId = source.Id, RevisionId = evidence.Id, Kind = "domain", Value = "example.test", Field = "message", SourceLine = 1, ReceivedAt = now, EvaluatedAt = now });
        SignatureFile file = new() { RevisionId = unused.Id, Path = "iocs/test.txt", Kind = 0, Digest = new byte[32], Content = [1] };
        db.SignatureFiles.Add(file);
        db.SignatureFiles.Add(new SignatureFile { RevisionId = unusedSecond.Id, Path = "iocs/second.txt", Kind = 0, Digest = new byte[32], Content = [1] });
        await db.SaveChangesAsync(token);
        db.IocEntries.Add(new IocEntry { SignatureFileRowId = file.RowId, LineNumber = 1, Kind = "domain", Value = "example.test" });
        await db.SaveChangesAsync(token);

        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SecurityAuditRetention retention = new(); System.Data.Common.DbConnection connection = db.Database.GetDbConnection(); System.Data.Common.DbTransaction sqlTransaction = transaction.GetDbTransaction(); DateTimeOffset cutoff = now.AddDays(-30);
        Assert.AreEqual(5L, await retention.CountAsync(connection, sqlTransaction, cutoff, token));
        Assert.AreEqual(5, await retention.DeleteBatchAsync(connection, sqlTransaction, cutoff, 10, token));
        Assert.AreEqual(0L, await retention.CountAsync(connection, sqlTransaction, cutoff, token));
        await transaction.CommitAsync(token);
        db.ChangeTracker.Clear();
        Assert.IsNotNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == unused.Id, token)).ContentPurgedAt);
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == previous.Id, token)).ContentPurgedAt);
        Assert.IsNull((await db.IntelligenceRevisions.SingleAsync(x => x.Id == evidence.Id, token)).ContentPurgedAt);
        Assert.IsTrue(await db.IntelligenceActivationEvents.AnyAsync(x => x.RevisionId == previous.Id, token));
        Assert.AreEqual(0, await db.SignatureFiles.CountAsync(token));
        Assert.AreEqual(0, await db.IocEntries.CountAsync(token));
    }, context.CancellationToken);
}
