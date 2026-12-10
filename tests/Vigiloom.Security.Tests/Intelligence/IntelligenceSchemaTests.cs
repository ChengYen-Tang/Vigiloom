using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Security.Cryptography;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IntelligenceSchemaTests(TestContext context)
{
    [TestMethod]
    public Task SourcePolicyMigration_UpgradesExistingSourcesAndProtectsSettings() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            string target = db.Database.GetMigrations().Single(x => x.EndsWith("_IntelligenceActivationHistory", StringComparison.Ordinal));
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(target, token);
            Guid id = Guid.CreateVersion7();
            string key = "cisa-kev";
            await db.Database.ExecuteSqlAsync($"INSERT INTO [security].[IntelligenceSources] ([Id], [Key], [Enabled]) VALUES ({id}, {key}, {true})", token);
            await migrator.MigrateAsync(null, token);
            IntelligenceSource source = await db.IntelligenceSources.SingleAsync(token);
            Assert.AreEqual(86_400, source.UpdateIntervalSeconds);
            Assert.AreEqual(259_200, source.StaleAfterSeconds);
            Assert.AreEqual(16 * 1024 * 1024, source.MaximumBytes);
            Assert.AreEqual(50_000, source.MaximumRecords);
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(target, token));
            Assert.AreEqual(51000, error.Number);
        }, context.CancellationToken);

    [TestMethod]
    public Task RevokedDigestIndexUpgradesExistingRevisionsAndCanBeRemovedWithoutLosingThem() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_AccommodateLargerYaraFiles", StringComparison.Ordinal));
            string current = db.Database.GetMigrations().Single(x => x.EndsWith("_IndexRevokedIntelligenceDigests", StringComparison.Ordinal));
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, token);

            IntelligenceSource source = new() { Key = "retained" };
            byte[] digest = new byte[32];
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.AddRange(Revision("first"), Revision("second"));
            await db.SaveChangesAsync(token);
            await migrator.MigrateAsync(current, token);

            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS [Value] FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'[security].[IntelligenceRevisions]')
                    AND name = N'IX_IntelligenceRevisions_RevokedDigest'
                    AND is_unique = 0 AND [type] = 2 AND has_filter = 1
                """).SingleAsync(token));
            IntelligenceRevision newer = Revision("third");
            newer.Revoked = false;
            db.IntelligenceRevisions.Add(newer);
            await db.SaveChangesAsync(token);
            Assert.AreEqual(2, await db.IntelligenceRevisions.CountAsync(x => x.SourceId == source.Id && x.Digest == digest && x.Revoked, token));

            await migrator.MigrateAsync(previous, token);
            Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS [Value] FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'[security].[IntelligenceRevisions]')
                    AND name = N'IX_IntelligenceRevisions_RevokedDigest'
                """).SingleAsync(token));
            Assert.AreEqual(3, await db.IntelligenceRevisions.CountAsync(x => x.SourceId == source.Id && x.Digest == digest, token));

            IntelligenceRevision Revision(string mapping) => new()
            {
                SourceId = source.Id, UpstreamVersion = "v1", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = digest, Artifact = [1], SchemaVersion = "test", MappingVersion = mapping,
                LicenseEvidence = "fixture", Revoked = true
            };
        }, context.CancellationToken);

    [TestMethod]
    public Task SignatureFileFingerprint_UpgradesExistingReviewedFilesAndTracksContentEdits() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_IndexRevokedIntelligenceDigests", StringComparison.Ordinal));
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, token);

            IntelligenceSource source = new() { Key = "signature-base" };
            IntelligenceRevision revision = new()
            {
                SourceId = source.Id, UpstreamVersion = "v1", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [1], SchemaVersion = "test", MappingVersion = "test", LicenseEvidence = "fixture"
            };
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.Add(revision);
            await db.SaveChangesAsync(token);
            byte[] original = [1, 2];
            string reviewedPath = "iocs/hash-iocs.txt";
            string unrelatedPath = "yara/other.yar";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO security.SignatureFiles (RevisionId, Path, Kind, Digest, Content)
                VALUES ({revision.Id}, {reviewedPath}, 0, {revision.Digest}, {original}),
                       ({revision.Id}, {unrelatedPath}, 1, {revision.Digest}, {original})
                """, token);

            await migrator.MigrateAsync(null, token);
            Assert.AreSequenceEqual(SHA256.HashData(original), await FingerprintAsync(reviewedPath));
            Assert.IsNull(await FingerprintAsync(unrelatedPath));
            byte[] replacement = [3, 4, 5];
            await db.Database.ExecuteSqlAsync($"UPDATE security.SignatureFiles SET Content = {replacement} WHERE Path = {reviewedPath}", token);
            Assert.AreSequenceEqual(SHA256.HashData(replacement), await FingerprintAsync(reviewedPath));

            await migrator.MigrateAsync(previous, token);
            byte[] retained = await db.Database.SqlQuery<byte[]>($"SELECT Content AS [Value] FROM security.SignatureFiles WHERE Path = {reviewedPath}").SingleAsync(token);
            Assert.AreSequenceEqual(replacement, retained);
            Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("""
                SELECT CASE WHEN COL_LENGTH('security.SignatureFiles', 'ContentFingerprint') IS NULL THEN 0 ELSE 1 END AS [Value]
                """).SingleAsync(token));

            Task<byte[]?> FingerprintAsync(string path) => db.SignatureFiles.AsNoTracking().Where(x => x.Path == path)
                .Select(x => x.ContentFingerprint).SingleAsync(token);
        }, context.CancellationToken);

    [TestMethod]
    public Task Migration_EmptyDowngradeWorks_AndRetainedSourcesPreventDowngrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string[] migrations = db.Database.GetMigrations().ToArray();
            int index = Array.FindIndex(migrations, x => x.EndsWith("_IntelligenceSources", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, index);
            string target = migrations[index - 1];
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(target, token);
            await migrator.MigrateAsync(null, token);
            db.IntelligenceSources.Add(new IntelligenceSource { Key = "retained" });
            await db.SaveChangesAsync(token);
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(target, token));
            Assert.AreEqual(51000, error.Number);
            Assert.AreEqual(1, await db.IntelligenceSources.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public async Task Activation_RequiresRevisionFromTheSameSource_AndFixtureCleansUp()
    {
        await ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            IntelligenceSource first = new() { Key = "first" };
            IntelligenceSource second = new() { Key = "second" };
            db.IntelligenceSources.AddRange(first, second);
            await db.SaveChangesAsync(token);
            IntelligenceRevision revision = new()
            {
                SourceId = first.Id, UpstreamVersion = "v1", ReleasedAt = DateTimeOffset.UtcNow,
                RetrievedAt = DateTimeOffset.UtcNow, Digest = new byte[32], Artifact = [1],
                SchemaVersion = "schema", MappingVersion = "raw-v1", LicenseEvidence = "license", RecordCount = 1
            };
            db.IntelligenceRevisions.Add(revision);
            await db.SaveChangesAsync(token);
            db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = second.Id, RevisionId = revision.Id, ActivatedAt = DateTimeOffset.UtcNow });
            DbUpdateException error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            Assert.IsInstanceOfType<SqlException>(error.InnerException);
            Assert.AreEqual(547, ((SqlException)error.InnerException).Number);
            db.ChangeTracker.Clear();
            db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = first.Id, RevisionId = revision.Id, ActivatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(token);
        }, context.CancellationToken);
        await ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using SecurityAnalysisDbContext db = new(options);
            Assert.AreEqual(0, await db.IntelligenceSources.CountAsync(token));
            Assert.AreEqual(0, await db.IntelligenceRevisions.CountAsync(token));
            Assert.AreEqual(0, await db.IntelligenceActivations.CountAsync(token));
        }, context.CancellationToken);
    }
}
