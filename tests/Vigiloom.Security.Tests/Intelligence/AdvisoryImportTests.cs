using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Operations.Application;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AdvisoryImportTests(TestContext context)
{
    [TestMethod]
    public Task Migration_RefusesToDiscardWiderSourceLimit() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            db.IntelligenceSources.Add(new IntelligenceSource { Key = "github-reviewed", Enabled = true, MaximumBytes = 1_073_741_824, MaximumRecords = 100_000 });
            await db.SaveChangesAsync(token);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_AdvisoryCredentials", StringComparison.Ordinal));
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(previous, token));
            Assert.AreEqual(51000, error.Number);
            Assert.AreEqual(1_073_741_824, await db.IntelligenceSources.AsNoTracking().Select(x => x.MaximumBytes).SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Migration_PreservesPendingProgressOnDowngrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            string target = db.Database.GetMigrations().Single(x => x.EndsWith("_KevNormalizedRecords", StringComparison.Ordinal));
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(target, token);
            await migrator.MigrateAsync(null, token);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
            db.AdvisoryImports.Add(new AdvisoryImport
            {
                SourceId = source.Id, SourceVersion = source.Version, WindowStart = new(2023, 1, 1),
                WindowEnd = new(2023, 2, 1), StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(token);
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(target, token));
            Assert.AreEqual(51000, error.Number);
            Assert.AreEqual(1, await db.AdvisoryImports.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Migration_RejectsDowngradeAfterReconciliationStarts() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
            db.AdvisoryImports.Add(new AdvisoryImport
            {
                SourceId = source.Id, SourceVersion = source.Version, WindowStart = new(2023, 1, 1),
                WindowEnd = new(2023, 2, 1), StartedAt = DateTimeOffset.UtcNow, Phase = 3, ReconciliationPhase = 2
            });
            await db.SaveChangesAsync(token);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_AdvisoryCursorRestart", StringComparison.Ordinal));
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(previous, token));
            Assert.AreEqual(51000, error.Number);
            Assert.AreEqual(2, await db.AdvisoryImports.AsNoTracking().Select(x => x.ReconciliationPhase).SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Begin_RejectsWindowCalculatedAgainstChangedBase() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            IntelligenceRevision a = new() { SourceId = source.Id, UpstreamVersion = "a", RetrievedAt = DateTimeOffset.UtcNow, Digest = new byte[32], Artifact = [], SchemaVersion = "test", MappingVersion = "test", LicenseEvidence = "test" };
            IntelligenceRevision b = new() { SourceId = source.Id, UpstreamVersion = "b", RetrievedAt = DateTimeOffset.UtcNow, Digest = Enumerable.Repeat((byte)1, 32).ToArray(), Artifact = [], SchemaVersion = "test", MappingVersion = "test", LicenseEvidence = "test" };
            byte[] originalVersion;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceRevisions.AddRange(a, b);
                db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = a.Id, ActivatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(token);
                IntelligenceActivation? active = await db.IntelligenceActivations.SingleAsync(token);
                originalVersion = active.Version.ToArray();
                active.RevisionId = b.Id;
                await db.SaveChangesAsync(token);
            }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            Assert.IsNull(await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token,
                verifyBase: true, expectedBaseId: a.Id, expectedBaseVersion: originalVersion));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(0, await check.AdvisoryImports.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SourceByteLimit_CoversBothPassesWithoutPartialPage(bool exact)
        => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            AdvisoryPage page = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, new string('a', 1100), null);
            byte[] emptyBytes = Encoding.UTF8.GetBytes("[]");
            AdvisoryPage empty = new([], null, emptyBytes, new(2023, 1, 1), new(2023, 2, 1), true, null);
            IntelligenceSource source = new()
            { Key = "github-reviewed", Enabled = true,
                MaximumBytes = page.RawBytes.Length + emptyBytes.Length - (exact ? 0 : 1) };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? import = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(import);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, import.Version, null, false, page, token));
            AdvisoryImport? state = await ReadAsync(contexts, token);
            Assert.AreEqual(exact ? AdvisoryStageResult.Stored : AdvisoryStageResult.LimitExceeded,
                await store.StageAsync(source.Id, import.Id, state.Version, null, true, empty, token));
            state = await ReadAsync(contexts, token);
            if (exact)
            {
                Assert.AreEqual(source.MaximumBytes, state.TotalBytes);
                Assert.AreEqual(AdvisoryStageResult.LimitExceeded, await store.StageAsync(source.Id, import.Id, state.Version, null, false, page, token));
            }
            else Assert.AreEqual(page.RawBytes.Length, state.TotalBytes);
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(exact ? 2 : 1, await check.AdvisoryImportPages.CountAsync(token));
            Assert.AreEqual(0, await check.IntelligenceActivations.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task SourceRecordLimit_CountsUniqueRecordsAcrossPages() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true, MaximumRecords = 1 };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? import = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(import);
            AdvisoryPage first = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "first", "YQ==");
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, import.Version, null, false, first, token));
            AdvisoryImport? state = await ReadAsync(contexts, token);
            AdvisoryPage duplicate = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "first", "Yg==", requested: "YQ==");
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, "YQ==", false, duplicate, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(1, state.RecordCount);
            Assert.AreEqual(first.RawBytes.Length + duplicate.RawBytes.Length, state.TotalBytes);
            AdvisoryPage another = Page("GHSA-efgh-2345-ijkl", "2023-01-04T00:00:00Z", null, "second", null, requested: "Yg==");
            Assert.AreEqual(AdvisoryStageResult.LimitExceeded, await store.StageAsync(source.Id, import.Id, state.Version, "Yg==", false, another, token));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(2, await check.AdvisoryImportPages.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task SourceRecordLimit_AlsoAppliesToReconciliation() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true, MaximumRecords = 1 };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? import = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(import);
            AdvisoryPage first = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "first", null);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, import.Version, null, false, first, token));
            AdvisoryImport? state = await ReadAsync(contexts, token);
            byte[] bytes = Encoding.UTF8.GetBytes("[]");
            AdvisoryPage empty = new([], null, bytes, new(2023, 1, 1), new(2023, 2, 1), true, null);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, null, true, empty, token));
            state = await ReadAsync(contexts, token);
            AdvisoryPage repeated = first with { NextCursor = "YQ==" };
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, null, false, repeated, token));
            state = await ReadAsync(contexts, token);
            AdvisoryPage another = Page("GHSA-efgh-2345-ijkl", "2023-01-04T00:00:00Z", null, "second", null, requested: "YQ==");
            Assert.AreEqual(AdvisoryStageResult.LimitExceeded, await store.StageAsync(source.Id, import.Id, state.Version, "YQ==", false, another, token));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(3, await check.AdvisoryImportPages.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task SourcePolicyChange_PreventsOldImportFromCommitting() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? import = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(import);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                IntelligenceSource? saved = await db.IntelligenceSources.SingleAsync(token);
                saved.UpdateIntervalSeconds = 43_200;
                await db.SaveChangesAsync(token);
            }
            AdvisoryPage page = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "first", null);
            Assert.AreEqual(AdvisoryStageResult.Conflict, await store.StageAsync(source.Id, import.Id, import.Version, null, false, page, token));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(0, await check.AdvisoryImportPages.CountAsync(token));
            Assert.AreEqual(0, await check.AdvisoryImportEntries.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task PagesAndCursorCommitTogether_AndConflictsCannotPublishPartialData() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? import = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(import);
            Assert.IsNull(await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token));
            AdvisoryPage first = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "first", "Abc=");
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, import.Version, null, false, first, token));
            Assert.AreEqual(AdvisoryStageResult.Conflict, await store.StageAsync(source.Id, import.Id, import.Version, null, false, first, token));
            AdvisoryImport? state = await ReadAsync(contexts, token);
            Assert.AreEqual("Abc=", state.Cursor);
            Assert.AreEqual(1, state.RecordCount);
            AdvisoryPage divergent = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "different", null, requested: "Abc=");
            Assert.AreEqual(AdvisoryStageResult.Invalid, await store.StageAsync(source.Id, import.Id, state.Version, "Abc=", false, divergent, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                Assert.AreEqual(1, await db.AdvisoryImportPages.CountAsync(token));
                Assert.AreEqual(1, await db.AdvisoryImportEntries.CountAsync(token));
                Assert.AreEqual(0, await db.IntelligenceActivations.CountAsync(token));
            }
            AdvisoryPage second = Page("GHSA-efgh-2345-ijkl", "2023-01-04T00:00:00Z", null, "second", "abc=", requested: "Abc=");
            Assert.AreEqual(AdvisoryStageResult.Conflict, await store.StageAsync(source.Id, import.Id, state.Version, "Abc=", false,
                second with { From = new(2022, 1, 1) }, token));
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, "Abc=", false, second, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual("abc=", state.Cursor);
            byte[] emptyBytes = Encoding.UTF8.GetBytes("[]");
            AdvisoryPage empty = new(AdvisoryPageValidator.Validate(emptyBytes), null, emptyBytes, new(2023, 1, 1), new(2023, 2, 1), false, "abc=");
            Assert.AreEqual(AdvisoryStageResult.Invalid, await store.StageAsync(source.Id, import.Id, state.Version, "abc=", false,
                empty with { NextCursor = "Abc=" }, token));
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, "abc=", false, empty, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(2, state.Phase);
            AdvisoryPage withdrawn = Page("GHSA-abcd-1234-efgh", "2023-01-05T00:00:00Z", "2023-01-05T00:00:00Z", "withdrawn", null, withdrawnFilter: true);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, import.Id, state.Version, null, true, withdrawn, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(3, state.Phase);
            Assert.AreEqual(4, state.PageCount);
            Assert.AreEqual(2, state.RecordCount);
            Assert.IsNull(await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                AdvisoryImportEntry entry = await db.AdvisoryImportEntries.SingleAsync(x => x.AdvisoryId == "GHSA-abcd-1234-efgh", token);
                Assert.IsNotNull(entry.WithdrawnAt);
                Assert.AreEqual(4, (await db.AdvisoryImportPages.SingleAsync(x => x.RowId == entry.PageRowId, token)).Number);
                Assert.AreEqual(0, await db.IntelligenceActivations.CountAsync(token));
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task WithdrawnAdvisoryWithUpdatedEpssAndCreditsCanResumeAndReconcileWithoutChangingRawDigest() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory contexts = new(new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? state = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(state);

            AdvisoryPage WithScore(int score, bool withdrawn)
            {
                AdvisoryPage page = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", "2023-01-02T00:00:00Z", "same", null, withdrawn);
                JsonNode data = JsonNode.Parse(page.RawBytes)!;
                data[0]!["epss"] = new JsonObject { ["percentage"] = score };
                if (score >= 2) data[0]!["credits"] = new JsonArray(new JsonObject { ["type"] = "reporter" });
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data);
                return page with { Records = AdvisoryPageValidator.Validate(bytes), RawBytes = bytes };
            }

            for (int index = 0; index < 4; index++)
            {
                bool withdrawn = index % 2 == 1;
                AdvisoryPage page = WithScore(index, withdrawn);
                Assert.AreEqual(AdvisoryStageResult.Stored,
                    await store.StageAsync(source.Id, state.Id, state.Version, null, withdrawn, page, token));
                state = await ReadAsync(contexts, token);
            }
            Assert.AreEqual(3, state.ReconciliationPhase);
            Assert.AreEqual(1, state.RecordCount);
            AdvisoryImportEntry[] entries = await db.AdvisoryImportEntries.AsNoTracking().ToArrayAsync(token);
            Assert.HasCount(2, entries);
            Assert.IsFalse(entries[0].Digest.SequenceEqual(entries[1].Digest));
            AdvisoryBuildResult result = await new AdvisoryRevisionBuilder(contexts, TimeProvider.System)
                .StageAsync(source.Id, state.Id, state.Version, token);
            Assert.IsNotNull(result.RevisionId);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    public Task Reconciliation_RequiresMatchingIndependentPass(int variant) =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            AdvisoryImportStore store = new(contexts, TimeProvider.System);
            AdvisoryImport? state = await store.BeginAsync(source.Id, new(2023, 1, 1), new(2023, 2, 1), token);
            Assert.IsNotNull(state);
            AdvisoryPage original = Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "original", null);
            byte[] emptyBytes = Encoding.UTF8.GetBytes("[]");
            AdvisoryPage emptyWithdrawn = new([], null, emptyBytes, new(2023, 1, 1), new(2023, 2, 1), true, null);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, state.Id, state.Version, null, false, original, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, state.Id, state.Version, null, true, emptyWithdrawn, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(3, state.Phase);
            AdvisoryPage check = variant switch
            {
                1 => Page("GHSA-abcd-1234-efgh", "2023-01-04T00:00:00Z", null, "changed", null),
                2 => Page("GHSA-efgh-2345-ijkl", "2023-01-03T00:00:00Z", null, "original", null),
                3 => Page("GHSA-abcd-1234-efgh", "2023-01-02T00:00:00Z", null, "changed", null),
                4 => Page("GHSA-abcd-1234-efgh", "2023-01-03T00:00:00Z", null, "changed", null),
                5 => original with { NextCursor = "additional" },
                _ => original
            };
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, state.Id, state.Version, null, false, check, token));
            state = await ReadAsync(contexts, token);
            if (variant == 5)
            {
                AdvisoryPage extra = Page("GHSA-efgh-2345-ijkl", "2023-01-04T00:00:00Z", null, "added", null, requested: "additional");
                Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, state.Id, state.Version, "additional", false, extra, token));
                state = await ReadAsync(contexts, token);
            }
            Assert.AreEqual(2, state.ReconciliationPhase);
            Assert.AreEqual(AdvisoryStageResult.Stored, await store.StageAsync(source.Id, state.Id, state.Version, null, true, emptyWithdrawn, token));
            state = await ReadAsync(contexts, token);
            Assert.AreEqual(variant == 0 ? 3 : 4, state.ReconciliationPhase);
            Assert.AreEqual(3, state.Phase);
            if (variant != 0)
            {
                Assert.AreEqual(variant is 1 or 5, await store.AcceptNewerReconciliationAsync(source.Id, state.Id, state.Version, token));
                state = await ReadAsync(contexts, token);
                Assert.AreEqual(variant is 1 or 5 ? 3 : 4, state.ReconciliationPhase);
            }
            await using SecurityAnalysisDbContext dbCheck = contexts.CreateDbContext();
            Assert.AreEqual(0, await dbCheck.IntelligenceActivations.CountAsync(token));
            if (variant == 5)
            {
                Assert.AreEqual(2, state.RecordCount);
                Assert.AreEqual(2, await dbCheck.AdvisoryImportEntries.CountAsync(x => !x.Reconciliation, token));
            }
            if (variant == 1)
            {
                AdvisoryImportEntry[] entries = await dbCheck.AdvisoryImportEntries.OrderBy(x => x.Reconciliation).ToArrayAsync(token);
                Assert.AreEqual(entries[1].PageRowId, entries[0].PageRowId);
                Assert.AreSequenceEqual(entries[1].Digest, entries[0].Digest);
                Assert.AreEqual(entries[1].UpdatedAt, entries[0].UpdatedAt);
                AdvisoryBuildResult result = await new AdvisoryRevisionBuilder(contexts, TimeProvider.System).StageAsync(source.Id, state.Id, state.Version, token);
                Assert.IsNotNull(result.RevisionId);
                IntelligencePublication publication = new(contexts, new OperationAuditWriter(), TimeProvider.System);
                Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateScheduledAsync(source.Id, result.RevisionId.Value, null, "", token));
                AdvisoryCatalog catalog = new(contexts, TimeProvider.System);
                AdvisorySnapshot? snapshot = await catalog.GetActiveAsync(token);
                AdvisoryLookupResult lookup = await catalog.FindCurrentAsync(source.Id, result.RevisionId.Value, snapshot.ActivationVersion!,
                    ["GHSA-abcd-1234-efgh"], token);
                Assert.AreEqual(AdvisoryAvailability.Ready, lookup.Availability);
                Assert.AreEqual(DateTimeOffset.Parse("2023-01-04T00:00:00Z"), lookup.Entries.Single().UpdatedAt);
            }
        }, context.CancellationToken);

    private static AdvisoryPage Page(string id, string updated, string? withdrawn, string summary, string? next,
        bool withdrawnFilter = false, string? requested = null)
    {
        string withdrawnJson = withdrawn is null ? "null" : $"\"{withdrawn}\"";
        byte[] raw = Encoding.UTF8.GetBytes($$"""
            [{"ghsa_id":"{{id}}","type":"reviewed","published_at":"2023-01-01T00:00:00Z",
              "updated_at":"{{updated}}","withdrawn_at":{{withdrawnJson}},"summary":"{{summary}}","vulnerabilities":[]}]
            """);
        return new(AdvisoryPageValidator.Validate(raw), next, raw, new(2023, 1, 1), new(2023, 2, 1), withdrawnFilter, requested);
    }

    private static async Task<AdvisoryImport> ReadAsync(Factory factory, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = factory.CreateDbContext();
        return await db.AdvisoryImports.AsNoTracking().SingleAsync(token);
    }

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
}
