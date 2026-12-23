using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Domain.Vulnerabilities;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class FindingModelSqlTests(TestContext context)
{
    [TestMethod]
    public Task Schema_BindsEvidenceToItsSourceAndProtectsHistory() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "test-a" };
            IntelligenceSource other = new() { Key = "test-b" };
            IntelligenceRevision revision = NewRevision(source.Id, 1);
            IntelligenceRevision wrongRevision = NewRevision(other.Id, 2);
            VulnerabilityFinding finding = new()
            { DeviceId = Guid.CreateVersion7(), SourceId = source.Id,
                PackageKey = "openssl:amd64", AdvisoryId = "UBUNTU-CVE-2025-0012",
                IdentityHash = FindingIdentity.Hash("openssl:amd64", "UBUNTU-CVE-2025-0012"),
                FirstEvaluatedAt = now, LastEvaluatedAt = now, LastRevisionId = revision.Id, LastPackageSnapshotId = Guid.CreateVersion7() };
            VulnerabilityEvaluation evaluation = new()
            { RunId = Guid.CreateVersion7(), FindingId = finding.Id, SourceId = source.Id, RevisionId = revision.Id,
                AgentId = Guid.CreateVersion7(), HostSnapshotId = Guid.CreateVersion7(), PackageSnapshotId = Guid.CreateVersion7(),
                EvaluatedAt = now, MatcherVersion = "v1", SourcePackage = "openssl", SourceVersion = "1.0-1", BinaryVersion = "1.0-1", Ecosystem = "Ubuntu:24.04:LTS", Architecture = "amd64" };
            db.IntelligenceSources.AddRange(source, other);
            db.IntelligenceRevisions.AddRange(revision, wrongRevision);
            db.VulnerabilityFindings.Add(finding);
            db.VulnerabilityEvaluations.Add(evaluation);
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            VulnerabilityHistory history = new(new Factory(options));
            Contracts.Vulnerabilities.VulnerabilityHistoryPage? page = await history.GetAsync(finding.DeviceId, finding.Id, now.AddMinutes(-1), now.AddMinutes(1), null, token);
            Assert.IsNotNull(page);
            Assert.HasCount(1, page.Items);
            Assert.AreEqual("Ubuntu:24.04:LTS", page.Items[0].Ecosystem);
            Assert.AreEqual(revision.Id, page.Items[0].RevisionId);
            Assert.IsNull(await history.GetAsync(Guid.CreateVersion7(), finding.Id, now.AddMinutes(-1), now.AddMinutes(1), null, token));
            await Assert.ThrowsAsync<ArgumentException>(() => history.GetAsync(finding.DeviceId, finding.Id, now.AddMinutes(-1), now.AddMinutes(1), "invalid", token));
            db.VulnerabilityEvaluations.Add(new VulnerabilityEvaluation { RunId = Guid.CreateVersion7(), FindingId = finding.Id, SourceId = other.Id, RevisionId = wrongRevision.Id,
                AgentId = evaluation.AgentId, HostSnapshotId = evaluation.HostSnapshotId, PackageSnapshotId = evaluation.PackageSnapshotId,
                EvaluatedAt = now, MatcherVersion = "v1", SourcePackage = "openssl", SourceVersion = "1.0-1", BinaryVersion = "1.0-1", Ecosystem = "Ubuntu:24.04:LTS", Architecture = "amd64" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            db.ChangeTracker.Clear();
            db.VulnerabilityEvaluations.Add(new VulnerabilityEvaluation { RunId = evaluation.RunId, FindingId = finding.Id, SourceId = source.Id, RevisionId = revision.Id,
                AgentId = evaluation.AgentId, HostSnapshotId = evaluation.HostSnapshotId, PackageSnapshotId = evaluation.PackageSnapshotId,
                EvaluatedAt = now, MatcherVersion = "v1", SourcePackage = "openssl", SourceVersion = "1.0-1", BinaryVersion = "1.0-1", Ecosystem = "Ubuntu:24.04:LTS", Architecture = "amd64" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            db.ChangeTracker.Clear();
            string[] migrations = db.Database.GetMigrations().ToArray();
            int compression = Array.FindIndex(migrations, id => id.EndsWith("_CompressEvaluationHistory", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, compression);
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[compression - 1], token);
            await VerifyEvidenceAsync("NONE");
            await migrator.MigrateAsync(null, token);
            await VerifyEvidenceAsync("PAGE");

            int index = Array.FindIndex(migrations, x => x.EndsWith("_VulnerabilityAssessment", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, index);
            await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(migrations[index - 1], token));
            Assert.AreEqual(1, await db.VulnerabilityEvaluations.CountAsync(token));

            async Task VerifyEvidenceAsync(string expected)
            {
                string[] modes = await db.Database.SqlQueryRaw<string>("""
                    SELECT data_compression_desc FROM sys.partitions
                    WHERE object_id = OBJECT_ID(N'security.VulnerabilityEvaluations') AND index_id > 0
                    """).ToArrayAsync(token);
                Assert.IsNotEmpty(modes);
                Assert.IsTrue(modes.All(mode => mode == expected));
                // The downgraded schema predates the shared Windows evidence column.
                Evidence saved = await db.VulnerabilityEvaluations.Select(x =>
                    new Evidence(x.RowId, x.RunId, x.FindingId, x.SourcePackage, x.SourceVersion, x.EvaluatedAt)).SingleAsync(token);
                Assert.AreEqual(evaluation.RowId, saved.RowId);
                Assert.AreEqual(evaluation.RunId, saved.RunId);
                Assert.AreEqual(evaluation.FindingId, saved.FindingId);
                Assert.AreEqual(evaluation.SourcePackage, saved.SourcePackage);
                Assert.AreEqual(evaluation.SourceVersion, saved.SourceVersion);
                Assert.AreEqual(evaluation.EvaluatedAt, saved.EvaluatedAt);
            }
        }, context.CancellationToken);

    private sealed record Evidence(long RowId, Guid RunId, Guid FindingId, string? SourcePackage, string? SourceVersion, DateTimeOffset EvaluatedAt);

    private static IntelligenceRevision NewRevision(Guid sourceId, byte value) => new()
    {
        SourceId = sourceId, UpstreamVersion = value.ToString(), RetrievedAt = DateTimeOffset.UtcNow,
        Digest = Enumerable.Repeat(value, 32).ToArray(), Artifact = [value], SchemaVersion = "v1",
        MappingVersion = "v1", LicenseEvidence = "test", RecordCount = 1
    };

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
}
