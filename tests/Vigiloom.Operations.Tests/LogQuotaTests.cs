using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LogQuotaTests(TestContext context)
{
    [TestMethod]
    public Task SharedQuotaUpdatesAndAuditsInOperationsDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<LogAdmissionDbContext>(database.ConnectionString, "logquota");
            services.AddModuleSqlServer<CentralLogsDbContext>(database.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            using ServiceProvider provider = services.BuildServiceProvider();
            await using (OperationsDbContext db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
                await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = await provider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>().CreateDbContextAsync(token))
                await db.Database.MigrateAsync(token);
            await using (CentralLogsDbContext db = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                int tables = await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('logs') AND name IN ('HostLogs', 'LogContexts', 'LogRecords')").SingleAsync(token);
                Assert.AreEqual(3, tables);
            }
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }));
                web.ConfigureTestServices(HostWorkers.RemoveBackgroundWork);
            });
            using HttpClient client = host.CreateClient();
            LogQuotaSettings? initial = await client.GetFromJsonAsync<LogQuotaSettings>("/internal/v1/log-quota", token);
            Assert.IsNotNull(initial);
            LogQuotaUpdate update = new(initial with { SourceRate = 30 }, Guid.CreateVersion7());
            using HttpResponseMessage saved = await client.PutAsJsonAsync("/internal/v1/log-quota", update, token);
            Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            LogQuotaSettings? current = await saved.Content.ReadFromJsonAsync<LogQuotaSettings>(cancellationToken: token);
            Assert.AreEqual(30, current?.SourceRate);
            using HttpResponseMessage stale = await client.PutAsJsonAsync("/internal/v1/log-quota", update, token);
            Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            await using OperationsDbContext verify = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await verify.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.AuditEvents").SingleAsync(token));
        }, context.CancellationToken);
}
