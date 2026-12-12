using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AuditEndpointTests(TestContext context)
{
    [TestMethod]
    public Task InboxAuditRoundTripsThroughItsOwnCategory() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:Operations", database.ConnectionString);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("Temporal:EnableOperationsWorker", "false");
                builder.ConfigureTestServices(HostWorkers.RemoveBackgroundWork);
            });
            using HttpClient client = host.CreateClient();
            IDbContextFactory<OperationsDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentInboxSettingsChanged details = new(86400, 7, 3600, 2, Convert.ToBase64String(new byte[8]), Convert.ToBase64String(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }));
            await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await new OperationAuditWriter().AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                    new OperationAudit(Guid.CreateVersion7(), Guid.CreateVersion7(), now, details), token);
                await transaction.CommitAsync(token);
            }
            string range = $"?from={Uri.EscapeDataString(now.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(1).ToString("O"))}";
            using (HttpResponseMessage response = await client.GetAsync("/internal/v1/audit/agent-inbox" + range, token))
            {
                response.EnsureSuccessStatusCode();
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                OperationAuditPage? page = await response.Content.ReadFromJsonAsync<OperationAuditPage>(cancellationToken: token);
                Assert.AreEqual(details, page!.Items.Single().AgentInboxSettings);
            }
            OperationAuditPage? general = await client.GetFromJsonAsync<OperationAuditPage>("/internal/v1/audit/general" + range, token);
            Assert.DoesNotContain(x => x.AgentInboxSettings is not null, general!.Items);
        }, context.CancellationToken);
}
