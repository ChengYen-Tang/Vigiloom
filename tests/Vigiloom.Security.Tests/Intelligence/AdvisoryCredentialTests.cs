using System.Data.Common;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AdvisoryCredentialTests(TestContext context)
{
    [TestMethod]
    public Task Migration_RefusesToDiscardProtectedCredential() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            EphemeralDataProtectionProvider protection = new();
            string encrypted = protection.CreateProtector(AdvisoryCredentials.ProtectionPurpose).Protect("ghp_test_token");
            db.IntelligenceSources.Add(new IntelligenceSource { Key = "github-reviewed", Enabled = true, ProtectedCredential = encrypted });
            await db.SaveChangesAsync(token);
            string previous = db.Database.GetMigrations().Single(x => x.EndsWith("_AdvisoryFailureStatus", StringComparison.Ordinal));
            SqlException error = await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(previous, token));
            Assert.AreEqual(51000, error.Number);
            Assert.AreEqual(encrypted, await db.IntelligenceSources.AsNoTracking().Select(x => x.ProtectedCredential).SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public void SharedKeyRing_AllowsSeparateWebAndWorkerProvidersToReadCredential()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vigiloom-advisory-keys-{Guid.NewGuid():N}");
        DirectoryInfo directory = Directory.CreateDirectory(path);
        try
        {
            static IDataProtectionProvider Provider(DirectoryInfo keys) => DataProtectionProvider.Create(keys,
                options => options.SetApplicationName("Vigiloom-test"));
            string encrypted = Provider(directory).CreateProtector(AdvisoryCredentials.ProtectionPurpose).Protect("ghp_test_token");
            Assert.AreEqual("ghp_test_token", Provider(directory).CreateProtector(AdvisoryCredentials.ProtectionPurpose).Unprotect(encrypted));
        }
        finally
        {
            string? full = Path.GetFullPath(path);
            string? parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(full), parent, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !Path.GetFileName(full).StartsWith("vigiloom-advisory-keys-", StringComparison.Ordinal) ||
                (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing to remove an unexpected key directory.");
            Directory.Delete(full, recursive: true);
        }
    }

    [TestMethod]
    public Task Credential_IsProtectedAuditedAndUsedOnlyForGitHubRequests() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            Factory contexts = new(options);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            IntelligenceSource source = new() { Key = "github-reviewed", Enabled = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            EphemeralDataProtectionProvider protection = new();
            Guid actor = Guid.CreateVersion7();
            const string secret = "ghp_sensitive_test_token";
            AdvisoryCredentialUpdate input = new(Convert.ToBase64String(source.Version), false, secret);
            AdvisoryCredentials failing = new(contexts, new FailingAudit(), protection, TimeProvider.System);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(source.Id, input, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) Assert.IsNull((await db.IntelligenceSources.SingleAsync(token)).ProtectedCredential);
            AdvisoryCredentials credentials = new(contexts, new OperationAuditWriter(), protection, TimeProvider.System);
            Assert.AreEqual(AdvisoryCredentialResult.Updated, await credentials.UpdateAsync(source.Id, input, actor, token));
            Assert.AreEqual(AdvisoryCredentialResult.Conflict, await credentials.UpdateAsync(source.Id, input, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                IntelligenceSource saved = await db.IntelligenceSources.SingleAsync(token);
                Assert.IsNotNull(saved.ProtectedCredential);
                Assert.DoesNotContain(secret, saved.ProtectedCredential);
            }
            IntelligenceSourcePage status = await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token);
            Assert.IsTrue(status.Items.Single().HasCredential);
            int calls = 0;
            ClientFactory clients = new(request =>
            {
                calls++;
                Assert.AreEqual("api.github.com", request.RequestUri!.Host);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual(secret, request.Headers.Authorization?.Parameter);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            });
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await new AdvisoryRefresh(contexts, clients, TimeProvider.System, protection).RunDueAsync(token));
            Assert.AreEqual(4, calls);
            OperationAuditPage audit = await new OperationAuditQueryService(new OperationsFactory(operationsOptions))
                .QueryIntelligenceAsync(new OperationAuditQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1)), token);
            Assert.HasCount(1, audit.Items);
            Assert.AreEqual(actor, audit.Items[0].ActorId);
            Assert.IsTrue(audit.Items[0].AdvisoryCredential?.Configured);
            Assert.DoesNotContain(secret, System.Text.Json.JsonSerializer.Serialize(audit));
            IntelligenceSourceView? current = (await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single();
            Assert.AreEqual(AdvisoryCredentialResult.Updated, await credentials.UpdateAsync(source.Id, new(current.Version, true, null), actor, token));
            Assert.IsFalse((await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single().HasCredential);
            int anonymousCalls = 0;
            ClientFactory anonymousClients = new(request =>
            {
                anonymousCalls++;
                Assert.IsNull(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            });
            Assert.AreEqual(AdvisoryRefreshResult.Staged, await new AdvisoryRefresh(contexts, anonymousClients, TimeProvider.System, protection).RunDueAsync(token));
            Assert.AreEqual(4, anonymousCalls);

            current = (await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single();
            Assert.AreEqual(AdvisoryCredentialResult.Updated, await credentials.UpdateAsync(source.Id, new(current.Version, false, secret), actor, token));
            int raceCalls = 0;
            ClientFactory racingClients = new(request =>
            {
                raceCalls++;
                Assert.AreEqual(secret, request.Headers.Authorization?.Parameter);
                using SecurityAnalysisDbContext db = contexts.CreateDbContext();
                string version = Convert.ToBase64String(db.IntelligenceSources.Single().Version);
                Assert.AreEqual(AdvisoryCredentialResult.Updated,
                    credentials.UpdateAsync(source.Id, new(version, false, "ghp_replacement_token"), actor, token).GetAwaiter().GetResult());
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            });
            Assert.AreEqual(AdvisoryRefreshResult.Conflict, await new AdvisoryRefresh(contexts, racingClients, TimeProvider.System, protection).RunDueAsync(token));
            Assert.AreEqual(1, raceCalls);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext()) Assert.AreEqual(0, (await db.AdvisoryImports.SingleAsync(x => x.Phase < 4, token)).PageCount);
        }, context.CancellationToken);

    [TestMethod]
    public Task InvalidProtectedCredential_DoesNotFallBackToAnonymous() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            Factory contexts = new(options);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                await db.Database.MigrateAsync(token);
                EphemeralDataProtectionProvider originalProtection = new();
                string protectedValue = originalProtection.CreateProtector(AdvisoryCredentials.ProtectionPurpose).Protect("ghp_test_token");
                db.IntelligenceSources.Add(new IntelligenceSource { Key = "github-reviewed", Enabled = true, ProtectedCredential = protectedValue });
                await db.SaveChangesAsync(token);
            }
            int calls = 0;
            ClientFactory clients = new(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });
            AdvisoryRefreshResult result = await new AdvisoryRefresh(contexts, clients, TimeProvider.System, new EphemeralDataProtectionProvider()).RunDueAsync(token);
            Assert.AreEqual(AdvisoryRefreshResult.Failed, result);
            Assert.AreEqual(0, calls);
            await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
            Assert.AreEqual("credential-unavailable", (await check.AdvisoryImports.SingleAsync(token)).FailureCode);
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
    private sealed class OperationsFactory(DbContextOptions<OperationsDbContext> options) : IDbContextFactory<OperationsDbContext>
    {
        public OperationsDbContext CreateDbContext() => new(options);
    }
    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Injected audit failure");
    }
    private sealed class ClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
}
