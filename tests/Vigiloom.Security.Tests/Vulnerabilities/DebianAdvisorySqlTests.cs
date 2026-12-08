using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using System.Text;
using System.Net;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DebianAdvisorySqlTests(TestContext context)
{
    [TestMethod]
    public Task Refresh_StagesGoodFeedAndPreservesItAfterInvalidUpdate() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext operations = new(operationsOptions)) await operations.Database.MigrateAsync(token);
            using FeedHandler handler = new() { Content = """{"openssl":{"CVE-1":{"releases":{"bookworm":{"status":"open"}}}}}""" };
            IntelligencePublication publication = new(new TestFactory(options), new OperationAuditWriter(), TimeProvider.System);
            DebianRefresh refresh = new(new TestFactory(options), new TestHttpFactory(handler), TimeProvider.System, publication);
            Assert.AreEqual(DebianRefreshResult.Disabled, await refresh.RunDueAsync(token));
            IntelligenceSource initial = await db.IntelligenceSources.SingleAsync(x => x.Key == "debian-security", token);
            IntelligencePolicy policy = new(new TestFactory(options), new OperationAuditWriter(), TimeProvider.System);
            IntelligencePolicyUpdate enable = new(true, initial.UpdateIntervalSeconds, initial.StaleAfterSeconds,
                initial.MaximumBytes, initial.MaximumRecords, Convert.ToBase64String(initial.Version));
            Assert.AreEqual(IntelligencePolicyResult.Updated, await policy.UpdateAsync(initial.Id, enable, Guid.CreateVersion7(), token));
            db.ChangeTracker.Clear();
            Assert.AreEqual(DebianRefreshResult.Staged, await refresh.RunDueAsync(token));
            Assert.AreEqual(DebianRefreshResult.NotDue, await refresh.RunDueAsync(token));
            IntelligenceSource? source = await db.IntelligenceSources.SingleAsync(x => x.Key == "debian-security", token);
            Assert.AreEqual(134217728, source.MaximumBytes);
            Assert.AreEqual(500000, source.MaximumRecords);
            Assert.IsNotNull(source.LastSuccessfulCheckAt);
            DateTimeOffset? previousSuccess = source.LastSuccessfulCheckAt;
            Guid revisionId = await db.IntelligenceRevisions.Where(x => x.SourceId == source.Id && x.Normalized).Select(x => x.Id).SingleAsync(token);
            Assert.AreEqual(revisionId, source.LastObservedRevisionId);
            Assert.AreEqual(revisionId, await db.IntelligenceActivations.Where(x => x.SourceId == source.Id).Select(x => x.RevisionId).SingleAsync(token));
            source.LastCheckedAt = DateTimeOffset.UtcNow.AddDays(-2);
            await db.SaveChangesAsync(token);
            handler.Content = "{}";
            Assert.AreEqual(DebianRefreshResult.Failed, await refresh.RunDueAsync(token));
            db.ChangeTracker.Clear();
            IntelligenceSource after = await db.IntelligenceSources.SingleAsync(x => x.Id == source.Id, token);
            Assert.AreEqual(previousSuccess, after.LastSuccessfulCheckAt);
            Assert.IsNotNull(after.LastError);
            Assert.IsTrue(await db.IntelligenceRevisions.AnyAsync(x => x.Id == revisionId && x.Normalized, token));
            Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(x => x.RevisionId == revisionId, token));
        }, context.CancellationToken);

    private sealed class TestHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FeedHandler : HttpMessageHandler
    {
        public required string Content { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(Content)) });
    }

    [TestMethod]
    public Task RefreshLease_DetectsTerminatedSqlSession() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            Guid sourceId = Guid.CreateVersion7();
            IntelligenceRefreshLease? lease = await IntelligenceRefreshLease.TryAcquireAsync(new TestFactory(options), sourceId, token);
            Assert.IsNotNull(lease);
            try
            {
                Assert.IsTrue(await lease.VerifyHeldAsync(token));
                await using SecurityAnalysisDbContext db = new(options);
                await db.Database.OpenConnectionAsync(token);
                await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
                int session = lease.SessionId;
                Assert.IsGreaterThan(50, session);
                command.CommandText = $"KILL {session}";
                await command.ExecuteNonQueryAsync(token);
                Assert.IsFalse(await lease.VerifyHeldAsync(token));
            }
            finally { await lease.DisposeAsync(); }
            await using IntelligenceRefreshLease? replacement = await IntelligenceRefreshLease.TryAcquireAsync(new TestFactory(options), sourceId, token);
            Assert.IsNotNull(replacement);
            Assert.IsTrue(await replacement.VerifyHeldAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Stage_PublishesOnlyCompleteRevisionAndKeepsFailedStagingUnavailable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            IntelligenceSource source = new() { Key = "debian-security", Enabled = true, MaximumBytes = 134217728, MaximumRecords = 500000 };
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
            byte[] version = source.Version.ToArray();
            DebianRevisionStage stage = new(new TestFactory(options), TimeProvider.System);
            byte[] good = Encoding.UTF8.GetBytes("""{"openssl":{"CVE-1":{"releases":{"bookworm":{"status":"resolved","fixed_version":"1.0-1"}}}}}""");
            DebianStageResult result = await stage.StageAsync(source.Id, version, good, "test evidence", token);
            Assert.AreEqual(DebianStageStatus.Staged, result.Status);
            Assert.IsNotNull(result.RevisionId);
            Assert.IsTrue(await db.IntelligenceRevisions.AnyAsync(x => x.Id == result.RevisionId && x.Normalized && x.RecordCount == 1, token));
            Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(x => x.RevisionId == result.RevisionId, token));
            Assert.AreEqual(DebianStageStatus.Unchanged, (await stage.StageAsync(source.Id, version, good, "test evidence", token)).Status);
            IntelligenceRevision? retained = await db.IntelligenceRevisions.SingleAsync(x => x.Id == result.RevisionId, token);
            retained.ContentPurgedAt = DateTimeOffset.UtcNow; retained.Normalized = false; retained.Artifact = [];
            db.IntelligenceActivationEvents.Add(new IntelligenceActivationEvent { SourceId = source.Id, RevisionId = retained.Id, OccurredAt = DateTimeOffset.UtcNow, Scheduled = true });
            await db.SaveChangesAsync(token); db.ChangeTracker.Clear();
            Assert.AreEqual(DebianStageStatus.Conflict, (await stage.StageAsync(source.Id, version, good, "test evidence", token)).Status);
            await db.DebianAdvisories.Where(x => x.RevisionId == result.RevisionId).ExecuteDeleteAsync(token);
            DebianStageResult restored = await stage.StageAsync(source.Id, version, good, "test evidence", token);
            Assert.AreEqual(DebianStageStatus.Staged, restored.Status); Assert.AreEqual(result.RevisionId, restored.RevisionId);
            Assert.IsNull((await db.IntelligenceRevisions.AsNoTracking().SingleAsync(x => x.Id == result.RevisionId, token)).ContentPurgedAt);
            Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(x => x.RevisionId == result.RevisionId, token));
            Assert.AreEqual(DebianStageStatus.Conflict, (await stage.StageAsync(source.Id, new byte[8], good, "test evidence", token)).Status);
            IEnumerable<string> entries = Enumerable.Range(0, 256).Select(i => $"\"CVE-{i:D3}\":{{\"releases\":{{\"bookworm\":{{\"status\":\"open\"}}}}}}");
            byte[] bad = Encoding.UTF8.GetBytes("{\"openssl\":{" + string.Join(",", entries) + ",\"CVE-000 \":{\"releases\":{\"bookworm\":{\"status\":\"open\"}}}}}");
            await Assert.ThrowsAsync<DbUpdateException>(() => stage.StageAsync(source.Id, version, bad, "test evidence", token));
            Assert.AreEqual(1, await db.IntelligenceRevisions.CountAsync(x => x.SourceId == source.Id && !x.Normalized, token));
            Guid pendingId = await db.IntelligenceRevisions.Where(x => x.SourceId == source.Id && !x.Normalized).Select(x => x.Id).SingleAsync(token);
            Assert.AreEqual(256, await db.DebianAdvisories.CountAsync(x => x.RevisionId == pendingId, token));
            Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(x => x.RevisionId == result.RevisionId, token));
            await Assert.ThrowsAsync<DbUpdateException>(() => stage.StageAsync(source.Id, version, bad, "test evidence", token));
            Assert.AreEqual(1, await db.IntelligenceRevisions.CountAsync(x => x.SourceId == source.Id && !x.Normalized, token));
            Guid retriedId = await db.IntelligenceRevisions.Where(x => x.SourceId == source.Id && !x.Normalized).Select(x => x.Id).SingleAsync(token);
            Assert.AreNotEqual(pendingId, retriedId);
            Assert.AreEqual(0, await db.DebianAdvisories.CountAsync(x => x.RevisionId == pendingId, token));
            Assert.AreEqual(256, await db.DebianAdvisories.CountAsync(x => x.RevisionId == retriedId, token));
            Assert.AreEqual(DebianStageStatus.Unchanged, (await stage.StageAsync(source.Id, version, good, "test evidence", token)).Status);
            Assert.AreEqual(0, await db.IntelligenceRevisions.CountAsync(x => x.SourceId == source.Id && !x.Normalized, token));
            Assert.AreEqual(0, await db.DebianAdvisories.CountAsync(x => x.RevisionId == retriedId, token));
            IntelligenceRevision revoked = new()
            { SourceId = source.Id, UpstreamVersion = "revoked", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = System.Security.Cryptography.SHA256.HashData(good), Artifact = [], SchemaVersion = "old", MappingVersion = "old",
                LicenseEvidence = "test", Revoked = true };
            db.IntelligenceRevisions.Add(revoked);
            await db.SaveChangesAsync(token);
            Assert.AreEqual(DebianStageStatus.Unavailable, (await stage.StageAsync(source.Id, version, good, "test evidence", token)).Status);
        }, context.CancellationToken);

    private sealed class TestFactory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    [TestMethod]
    public Task SourceLimits_AllowRealFeedAndRefuseUnsafeDowngrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int index = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, index);
            IntelligenceSource source = new() { Key = "debian-security", Enabled = true, MaximumBytes = 134217728, MaximumRecords = 500000 };
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
            IMigrator migrator = db.GetService<IMigrator>();
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[index - 1], token));
            Assert.AreEqual(134217728, await db.IntelligenceSources.Where(x => x.Id == source.Id).Select(x => x.MaximumBytes).SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Migration_IndexesRevisionReleasePackageAndRejectsDuplicateScope() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int index = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, index);
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[index - 1], token);
            await migrator.MigrateAsync(null, token);
            IntelligenceSource source = new() { Key = "debian-test", Enabled = true };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "test", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = "test", MappingVersion = "test", LicenseEvidence = "test" };
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.Add(revision);
            await db.SaveChangesAsync(token);
            DebianAdvisory Record(string release) => new() { RevisionId = revision.Id, Release = release, SourcePackage = "openssl",
                AdvisoryId = "CVE-2026-34182", State = (int)DebianAdvisoryState.FixedVersion, FixedVersion = "3.0.20-1~deb12u2" };
            db.DebianAdvisories.AddRange(Record("bookworm"), Record("trixie"));
            await db.SaveChangesAsync(token);
            Assert.AreEqual(1, await db.DebianAdvisories.CountAsync(x => x.RevisionId == revision.Id && x.Release == "bookworm" && x.SourcePackage == "openssl", token));
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[index - 1], token));
            Assert.AreEqual(2, await db.DebianAdvisories.CountAsync(x => x.RevisionId == revision.Id, token));
            db.DebianAdvisories.Add(Record("bookworm"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
        }, context.CancellationToken);
}
