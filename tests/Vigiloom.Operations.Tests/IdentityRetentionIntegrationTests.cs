extern alias IdentityHost;

using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Retention;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Application.Retention;
using Vigiloom.Operations.Persistence;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IdentityRetentionIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OperationsPolicyControlsIdentityRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, token) =>
        {
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<IdentityAccessDbContext> identityOptions = new DbContextOptionsBuilder<IdentityAccessDbContext>().UseSqlServer(identityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "identity")).Options;
            await using (IdentityAccessDbContext db = new(identityOptions))
            {
                await db.Database.MigrateAsync(token);
                Guid account = Guid.CreateVersion7();
                DateTimeOffset now = DateTimeOffset.UtcNow;
                db.AccountAuditEvents.AddRange(new AccountAuditEvent(null, account, "Updated", now.AddDays(-40)),
                    new AccountAuditEvent(null, account, "Updated", now.AddDays(-5)),
                    new AccountAuditEvent(null, account, "InitialAdministratorCreated", now.AddDays(-40)));
                db.ApiCredentialAuditEvents.Add(new ApiCredentialAuditEvent(account, Guid.CreateVersion7(), "ApiCredentialIssued", now.AddDays(-40)));
                await db.SaveChangesAsync(token);
            }
            using WebApplicationFactory<IdentityHost::Program> identity = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(web =>
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:VigiloomIdentity"] = identityDb.ConnectionString })));
            using HttpClient identityClient = identity.CreateClient();
            using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Testing");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Services:Identity:Url", "http://identity");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.AddHttpClient<RemoteIdentityAuditRetention>().ConfigurePrimaryHttpMessageHandler(() => identity.Server.CreateHandler());
                });
            });
            using HttpClient client = operations.CreateClient();
            AuditRetentionSnapshot? settings = await client.GetFromJsonAsync<AuditRetentionSnapshot>("/internal/v1/history/retention", token);
            Guid actor = Guid.CreateVersion7();
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/history/retention/preview", new RetentionPreviewChange(actor, new(30, settings!.Version)), token);
            previewResponse.EnsureSuccessStatusCode();
            AuditRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<AuditRetentionPreview>(cancellationToken: token);
            Assert.AreEqual(2L, preview!.AffectedRecords);
            using HttpResponseMessage updated = await client.PutAsJsonAsync("/internal/v1/history/retention", new RetentionChange(actor, new(30, settings.Version, preview.ConfirmationToken)), token);
            updated.EnsureSuccessStatusCode();
            await using (AsyncServiceScope scope = operations.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditRetentionCleanup>().RunAsync(token);
            await using IdentityAccessDbContext check = new(identityOptions);
            AccountAuditEvent[] remaining = await check.AccountAuditEvents.ToArrayAsync(token);
            Assert.HasCount(2, remaining);
            Assert.IsTrue(remaining.Any(item => item.Action == "InitialAdministratorCreated"));
            Assert.IsTrue(remaining.Any(item => item.Action == "Updated"));
            Assert.AreEqual(0, await check.ApiCredentialAuditEvents.CountAsync(token));
        }, outerToken), context.CancellationToken);
}
