extern alias SecurityHost;

using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Application.Retention;
using Vigiloom.Operations.Persistence;
using SecurityHost::Vigiloom.Security.Domain;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityRetentionIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OperationsPolicyControlsSecurityRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (securityDb, token) =>
        {
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DbContextOptions<SchedulingDbContext> securityScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(securityScheduling))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-40);
                await db.Database.ExecuteSqlAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, CompletedAt) VALUES ({Guid.CreateVersion7()}, {Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type}, {"{}"}, {old}, {old}, {2}, {1}, {old})", token);
            }
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                foreach (int age in new[] { 40, 5 })
                    db.YaraScans.Add(new YaraScan { Id = Guid.CreateVersion7(), AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(),
                        RequestedBy = Guid.CreateVersion7(), FilePath = $"/tmp/{age}", Rules = "rule test { condition: true }", MaximumBytes = 1024,
                        TimeoutSeconds = 30, RequestedAt = now.AddDays(-age), CompletedAt = now.AddDays(-age) });
                await db.SaveChangesAsync(token);
            }
            using WebApplicationFactory<SecurityHost::Program> security = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("RabbitMQ:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }));
            });
            using HttpClient securityClient = security.CreateClient();
            using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Testing");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Services:Security:Url", "http://security");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.AddHttpClient<RemoteSecurityRetention>().ConfigurePrimaryHttpMessageHandler(() => security.Server.CreateHandler());
                    services.AddHttpClient("work-history-Security").ConfigurePrimaryHttpMessageHandler(() => security.Server.CreateHandler());
                });
            });
            using HttpClient client = operations.CreateClient();
            AuditRetentionSnapshot? settings = await client.GetFromJsonAsync<AuditRetentionSnapshot>("/internal/v1/history/retention", token);
            Guid actor = Guid.CreateVersion7();
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/history/retention/preview", new RetentionPreviewChange(actor, new(30, settings!.Version)), token);
            previewResponse.EnsureSuccessStatusCode();
            AuditRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<AuditRetentionPreview>(cancellationToken: token);
            Assert.AreEqual(1L, preview!.AffectedRecords);
            Assert.AreEqual(1L, preview.BackgroundJobs);
            using HttpResponseMessage updated = await client.PutAsJsonAsync("/internal/v1/history/retention", new RetentionChange(actor, new(30, settings.Version, preview!.ConfirmationToken)), token);
            updated.EnsureSuccessStatusCode();
            await using (AsyncServiceScope scope = operations.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditRetentionCleanup>().RunAsync(token);
            await using SecurityAnalysisDbContext check = new(securityOptions);
            Assert.AreEqual("/tmp/5", (await check.YaraScans.SingleAsync(token)).FilePath);
            await using SchedulingDbContext checkJobs = new(securityScheduling);
            Assert.AreEqual(0, await checkJobs.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
        }, outerToken), context.CancellationToken);
}
