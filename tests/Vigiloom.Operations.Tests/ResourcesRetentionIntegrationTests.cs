extern alias ResourcesHost;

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
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ResourcesRetentionIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OperationsPolicyControlsDeviceAuditRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDb, token) =>
        {
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<ResourcesDbContext> resourcesOptions = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(resourcesDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            DbContextOptions<SchedulingDbContext> resourcesScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourcesDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(resourcesScheduling)) await db.Database.MigrateAsync(token);
            await using (ResourcesDbContext db = new(resourcesOptions))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                Device device = new("retention-device", "127.0.0.1", false, now);
                db.Devices.Add(device);
                db.DeviceAudits.AddRange(new DeviceAudit(device.Id, Guid.CreateVersion7(), "updated", now.AddDays(-40)),
                    new DeviceAudit(device.Id, Guid.CreateVersion7(), "updated", now.AddDays(-5)));
                await db.SaveChangesAsync(token);
            }
            using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Temporal:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Resources"] = resourcesDb.ConnectionString }));
                web.ConfigureTestServices(HostWorkers.RemoveBackgroundWork);
            });
            using HttpClient resourcesClient = resources.CreateClient();
            using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Testing");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Services:Resources:Url", "http://resources");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.AddHttpClient<RemoteResourcesAuditRetention>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient("work-history-Resources").ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                });
            });
            using HttpClient client = operations.CreateClient();
            AuditRetentionSnapshot? settings = await client.GetFromJsonAsync<AuditRetentionSnapshot>("/internal/v1/history/retention", token);
            Guid actor = Guid.CreateVersion7();
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/history/retention/preview", new RetentionPreviewChange(actor, new(30, settings!.Version)), token);
            previewResponse.EnsureSuccessStatusCode();
            AuditRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<AuditRetentionPreview>(cancellationToken: token);
            Assert.AreEqual(1L, preview!.AffectedRecords);
            using HttpResponseMessage updated = await client.PutAsJsonAsync("/internal/v1/history/retention", new RetentionChange(actor, new(30, settings.Version, preview.ConfirmationToken)), token);
            updated.EnsureSuccessStatusCode();
            await using (AsyncServiceScope scope = operations.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditRetentionCleanup>().RunAsync(token);
            await using ResourcesDbContext check = new(resourcesOptions);
            Assert.IsGreaterThan(DateTimeOffset.UtcNow.AddDays(-30), (await check.DeviceAudits.SingleAsync(token)).OccurredAt);
        }, outerToken), context.CancellationToken);
}
