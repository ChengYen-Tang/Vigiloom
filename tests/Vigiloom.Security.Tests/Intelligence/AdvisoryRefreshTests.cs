using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AdvisoryRefreshTests(TestContext context)
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();
    [TestMethod]
    public Task InvalidPageRetriesAfterDelayWithoutDiscardingProgress() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory contexts = new(new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options);
            TestClock clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(++calls == 2 ? "invalid" : "[]", Encoding.UTF8, "application/json") });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            Assert.AreEqual(2, calls);
            clock.Advance(TimeSpan.FromHours(1));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Assert.AreEqual(5, calls);
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            AdvisoryImport saved = await db.AdvisoryImports.SingleAsync(token);
            Assert.IsNull(saved.FailureCode);
            Assert.AreEqual(4, saved.PageCount);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_RecordsInterruptedResponseWithoutAdvancingImport() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            ClientFactory clients = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenResponseStream()) });
            AdvisoryRefresh refresh = new(contexts, clients, TimeProvider.System, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            AdvisoryImport import = await db.AdvisoryImports.SingleAsync(token);
            Assert.AreEqual("fetch-failed", import.FailureCode);
            Assert.AreEqual(0, import.PageCount);
            Assert.IsNull(import.Cursor);
            Assert.AreEqual(0, await db.IntelligenceRevisions.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RevokedProvenance_RebuildsFullWindowWithoutReusingRevokedEntries(bool revokeAncestor) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Factory contexts = new(options);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationOptions)) await db.Database.MigrateAsync(token);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            ClientFactory clients = new(request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.Query.Contains("is_withdrawn=true", StringComparison.Ordinal) ? "[]" :
                    """[{"ghsa_id":"GHSA-abcd-1234-efgh","type":"reviewed","published_at":"2023-01-01T00:00:00Z","updated_at":"2023-01-03T00:00:00Z","withdrawn_at":null,"vulnerabilities":[]}]""", Encoding.UTF8, "application/json")
            });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Guid sourceId;
            Guid firstId;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                AdvisoryImport? import = await db.AdvisoryImports.SingleAsync(token);
                sourceId = import.SourceId; firstId = import.ResultRevisionId!.Value;
            }
            Guid actor = Guid.CreateVersion7();
            IntelligencePublication publisher = new(contexts, new OperationAuditWriter(), clock);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(sourceId, firstId, null, "", false, actor, token));
            Guid activeId = firstId;
            if (revokeAncestor)
            {
                clock.Advance(TimeSpan.FromDays(2));
                Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
                await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
                AdvisoryImport? second = await db.AdvisoryImports.SingleAsync(x => x.BaseRevisionId == firstId && x.Phase == 4, token);
                string initialVersion = Convert.ToBase64String((await db.IntelligenceActivations.SingleAsync(token)).Version);
                activeId = second.ResultRevisionId!.Value;
                Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(sourceId, activeId, firstId, initialVersion, false, actor, token));
            }
            Assert.AreEqual(IntelligenceRevocationResult.Revoked, await new IntelligenceRevocation(contexts, new OperationAuditWriter(), clock)
                .RevokeAsync(sourceId, firstId, actor, token));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Guid replacementId;
            string version;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                AdvisoryImport? rebuilt = await db.AdvisoryImports.SingleAsync(x => x.BaseRevisionId == activeId && x.ResultRevisionId != null && x.Phase == 4, token);
                Assert.AreEqual(new DateOnly(1970, 1, 1), rebuilt.WindowStart);
                Assert.AreEqual(activeId, rebuilt.BaseRevisionId);
                replacementId = rebuilt.ResultRevisionId!.Value;
                Guid[] origins = await (from member in db.AdvisoryRevisionEntries join entry in db.AdvisoryImportEntries on member.EntryRowId equals entry.RowId
                    where member.RevisionId == replacementId select entry.ImportId).ToArrayAsync(token);
                Assert.IsNotEmpty(origins);
                Assert.IsTrue(origins.All(id => id == rebuilt.Id));
                version = Convert.ToBase64String((await db.IntelligenceActivations.SingleAsync(token)).Version);
            }
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(sourceId, replacementId, activeId, version, false, actor, token));
            await using SecurityAnalysisDbContext final = contexts.CreateDbContext();
            Assert.IsTrue((await final.IntelligenceRevisions.SingleAsync(x => x.Id == firstId, token)).Revoked);
            Assert.AreEqual(replacementId, (await final.IntelligenceActivations.SingleAsync(token)).RevisionId);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_ConflictingBaseContentCanBeRecovered() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Factory contexts = new(options);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationOptions)) await db.Database.MigrateAsync(token);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            bool changed = false;
            ClientFactory clients = new(request =>
            {
                string payload = request.RequestUri!.Query.Contains("is_withdrawn=true", StringComparison.Ordinal) ? "[]" :
                    $$"""[{"ghsa_id":"GHSA-abcd-1234-efgh","type":"reviewed","published_at":"2023-01-01T00:00:00Z","updated_at":"2023-01-03T00:00:00Z","withdrawn_at":null,"summary":"{{(changed ? "changed" : "original")}}","vulnerabilities":[]}]""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Guid sourceId;
            Guid activeId;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                AdvisoryImport? initial = await db.AdvisoryImports.SingleAsync(token);
                sourceId = initial.SourceId;
                activeId = initial.ResultRevisionId!.Value;
                db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = sourceId, RevisionId = activeId, ActivatedAt = clock.GetUtcNow() });
                await db.SaveChangesAsync(token);
            }
            changed = true;
            clock.Advance(TimeSpan.FromDays(2));
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            IntelligenceStatus status = new(contexts, clock);
            AdvisoryImportProgressView? failed = await status.GetAdvisoryProgressAsync(sourceId, token);
            Assert.IsNotNull(failed);
            Assert.AreEqual("failed", failed.State);
            Assert.AreEqual("invalid-response", failed.FailureCode);
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            AdvisoryRecovery recovery = new(contexts, new OperationAuditWriter(), clock);
            Assert.AreEqual(AdvisoryRecoveryResult.Abandoned, await recovery.AbandonAsync(sourceId,
                new AdvisoryImportRecoveryRequest(failed.ImportId!.Value, failed.Version!), Guid.CreateVersion7(), token));
            changed = false;
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual(activeId, (await check.IntelligenceActivations.SingleAsync(token)).RevisionId);
            Assert.AreEqual(2, await check.IntelligenceRevisions.CountAsync(token));
        }, context.CancellationToken);
    [TestMethod]
    public Task Progress_WaitsForSourceWriterBeforeReadingImport() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            AdvisoryRefresh refresh = new(contexts, new ClientFactory(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)), clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Guid sourceId;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) sourceId = (await db.IntelligenceSources.SingleAsync(token)).Id;
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using (SqlCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = @id";
                command.Parameters.AddWithValue("@id", sourceId);
                await command.ExecuteScalarAsync(token);
                command.CommandText = "UPDATE [security].[AdvisoryImports] SET [PageCount] = [PageCount] WHERE [SourceId] = @id";
                await command.ExecuteNonQueryAsync(token);
            }
            IntelligenceStatus status = new(contexts, clock);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            Task<AdvisoryImportProgressView?> read = status.GetAdvisoryProgressAsync(sourceId, deadline.Token);
            try
            {
                await using (SqlConnection observer = new(database.ConnectionString))
                {
                    await observer.OpenAsync(deadline.Token);
                    await using SqlCommand command = observer.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE [blocking_session_id] = @blocker";
                    command.Parameters.AddWithValue("@blocker", connection.ServerProcessId);
                    while ((int)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
                        await Task.Delay(50, deadline.Token);
                }
                await using (SqlCommand command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "UPDATE [security].[IntelligenceSources] SET [LastError] = 'test' WHERE [Id] = @id";
                    command.Parameters.AddWithValue("@id", sourceId);
                    await command.ExecuteNonQueryAsync(deadline.Token);
                }
                await transaction.CommitAsync(deadline.Token);
                Assert.AreEqual("rate-limited", (await read.WaitAsync(deadline.Token))?.State);
            }
            finally
            {
                await deadline.CancelAsync();
                if (transaction.Connection is not null)
                {
                    try { await transaction.RollbackAsync(CancellationToken.None); }
                    catch (Exception error) when (error is InvalidOperationException or SqlException) { }
                }
                try { await read; }
                catch (Exception) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_ReportsSanitizedFailureAndClearsItAfterRecovery() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ => ++calls switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("sensitive upstream data") },
                2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") }
            });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Failed, await refresh.RunDueAsync(token));
            Guid sourceId;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) sourceId = (await db.IntelligenceSources.SingleAsync(token)).Id;
            IntelligenceStatus status = new(contexts, clock);
            AdvisoryImportProgressView? failed = await status.GetAdvisoryProgressAsync(sourceId, token);
            Assert.IsNotNull(failed);
            Assert.AreEqual("failed", failed.State);
            Assert.AreEqual("fetch-failed", failed.FailureCode);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            AdvisoryImportProgressView? limited = await status.GetAdvisoryProgressAsync(sourceId, token);
            Assert.IsNotNull(limited);
            Assert.AreEqual("rate-limited", limited.State);
            Assert.IsNotNull(limited.RetryAt);
            clock.Advance(TimeSpan.FromMinutes(2));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            AdvisoryImportProgressView? recovered = await status.GetAdvisoryProgressAsync(sourceId, token);
            Assert.IsNotNull(recovered);
            Assert.AreEqual("awaiting-activation", recovered.State);
            Assert.IsNull(recovered.FailureCode);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_ResumesRateLimitedImportAndWaitsForActivation() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ => ++calls == 1
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(1, calls);
            clock.Advance(TimeSpan.FromMinutes(2));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Assert.AreEqual(5, calls);
            Assert.AreEqual(AdvisoryRefreshResult.AwaitingActivation, await refresh.RunDueAsync(token));
            Assert.AreEqual(5, calls);
            await using (SecurityAnalysisDbContext check = contexts.CreateDbContext())
            {
                AdvisoryImport import = await check.AdvisoryImports.SingleAsync(token);
                IntelligenceSource source = await check.IntelligenceSources.SingleAsync(token);
                Assert.AreEqual(1_073_741_824, source.MaximumBytes);
                Assert.AreEqual(100_000, source.MaximumRecords);
                Assert.AreEqual(new DateOnly(1970, 1, 1), import.WindowStart);
                Assert.AreEqual(new DateOnly(2023, 2, 28), import.WindowEnd);
                Assert.IsNotNull(import.ResultRevisionId);
                Assert.AreEqual(0, await check.IntelligenceActivations.CountAsync(token));
            }
            clock.Advance(TimeSpan.FromDays(4));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Assert.AreEqual(9, calls);
            await using (SecurityAnalysisDbContext check = contexts.CreateDbContext()) Assert.AreEqual(2, await check.IntelligenceRevisions.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_UsesOverlapFromActivatedRevision() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            ClientFactory clients = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                AdvisoryImport first = await db.AdvisoryImports.SingleAsync(token);
                Assert.IsNotNull(first.ResultRevisionId);
                db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = first.SourceId, RevisionId = first.ResultRevisionId.Value, ActivatedAt = clock.GetUtcNow() });
                await db.SaveChangesAsync(token);
            }
            clock.Advance(TimeSpan.FromDays(2));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            AdvisoryImport latest = await check.AdvisoryImports.OrderByDescending(x => x.StartedAt).FirstAsync(token);
            Assert.AreEqual(new DateOnly(2023, 2, 21), latest.WindowStart);
            Assert.AreEqual(new DateOnly(2023, 3, 2), latest.WindowEnd);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_RefreshesAfterCandidatePolicyChanges() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") }; });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                (await db.IntelligenceSources.SingleAsync(token)).UpdateIntervalSeconds = 300;
                await db.SaveChangesAsync(token);
            }
            clock.Advance(TimeSpan.FromMinutes(11));
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await refresh.RunDueAsync(token));
            Assert.AreEqual(8, calls);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_PolicyChangesDuringRequestStillPreserveRateLimit() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ =>
            {
                calls++;
                if (calls == 1)
                {
                    using SecurityAnalysisDbContext db = contexts.CreateDbContext();
                    db.IntelligenceSources.Single().UpdateIntervalSeconds = 43_200;
                    db.SaveChanges();
                }
                HttpResponseMessage? response = new(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
                return response;
            });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(AdvisoryRefreshResult.Deferred, await refresh.RunDueAsync(token));
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(1, calls);
            clock.Advance(TimeSpan.FromMinutes(61));
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(2, calls);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_LateLimitOnAbandonedImportBlocksNewGeneration() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.TooManyRequests); });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            AdvisoryImportStore store = new(contexts, clock);
            AdvisoryImport old;
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) old = await db.AdvisoryImports.AsNoTracking().SingleAsync(token);
            Assert.IsTrue(await store.AbandonAsync(old.SourceId, old.Id, old.Version, token));
            clock.Advance(TimeSpan.FromMinutes(2));
            AdvisoryImport? next = await store.BeginAsync(old.SourceId, old.WindowStart, old.WindowEnd, token);
            Assert.IsNotNull(next);
            Assert.IsTrue(await store.DeferAsync(old.SourceId, old.Id, clock.GetUtcNow().AddHours(1), token));
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(1, calls);
        }, context.CancellationToken);

    [TestMethod]
    public Task RunDue_PolicyChangeAbandonsStaleImportBeforeRetry() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(new DateTimeOffset(2023, 3, 1, 0, 0, 0, TimeSpan.Zero));
            int calls = 0;
            ClientFactory clients = new(_ =>
            {
                calls++;
                HttpResponseMessage? response = new(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
                return response;
            });
            AdvisoryRefresh refresh = new(contexts, clients, clock, Protection);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                (await db.IntelligenceSources.SingleAsync(token)).UpdateIntervalSeconds = 43_200;
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(AdvisoryRefreshResult.Deferred, await refresh.RunDueAsync(token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) Assert.AreEqual(5, (await db.AdvisoryImports.SingleAsync(token)).Phase);
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(1, calls);
            clock.Advance(TimeSpan.FromMinutes(61));
            Assert.AreEqual(AdvisoryRefreshResult.RateLimited, await refresh.RunDueAsync(token));
            Assert.AreEqual(2, calls);
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
    private sealed class ClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan value) => now += value;
    }
}
