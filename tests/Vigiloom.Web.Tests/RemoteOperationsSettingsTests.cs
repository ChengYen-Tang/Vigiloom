extern alias OperationsHost;
using Vigiloom.Infrastructure.Clients.Platform;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using OperationsHost::Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteOperationsSettingsTests(TestContext context)
{
    [TestMethod]
    public Task WebUpdatesOperationsRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (legacy, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operations, token) =>
        {
            DbContextOptions<OperationsDbContext> opsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operations.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operations.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (OperationsDbContext db = new(opsOptions)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<OperationsHost::Program> operationsHost = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Temporal:EnableOperationsWorker", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operations.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAuditRetentionSource>();
                    services.RemoveAll<IBackgroundHistorySource>();
                    foreach (ServiceDescriptor? item in services.Where(x => x.ImplementationType?.Name is "WorkDispatcher" or "LineAggregationWorker").ToArray()) services.Remove(item);
                });
            });
            using HttpClient operationsClient = operationsHost.CreateClient();
            using WebApplicationFactory<Program> webHost = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Vigiloom"] = legacy.ConnectionString, ["Services:Operations:Url"] = "http://operations" }));
                web.ConfigureTestServices(services =>
                {
                    services.AddHttpClient(nameof(AuditRetentionAccess)).ConfigurePrimaryHttpMessageHandler(() => operationsHost.Server.CreateHandler());
                });
            });
            await using AsyncServiceScope scope = webHost.Services.CreateAsyncScope();
            AuditRetentionAccess retention = scope.ServiceProvider.GetRequiredService<AuditRetentionAccess>();
            Guid actor = Guid.CreateVersion7();
            AuditRetentionSnapshot current = await retention.GetAsync(token);
            AuditRetentionPreview? preview = await retention.PreviewAsync(new AuditRetentionPreviewRequest(30, current.Version), actor, token);
            Assert.IsNotNull(preview);
            AuditRetentionSnapshot? saved = await retention.UpdateAsync(new AuditRetentionInput(30, current.Version, preview.ConfirmationToken), actor, token);
            Assert.AreEqual(30, saved!.Days);
            Assert.AreEqual(30, (await retention.GetAsync(token)).Days);
            Assert.IsNull(await retention.PreviewAsync(new AuditRetentionPreviewRequest(30, current.Version), actor, token));

            await using OperationsDbContext verify = new(opsOptions);
            Assert.AreEqual(30, await verify.Database.SqlQueryRaw<int>("SELECT Days AS [Value] FROM operations.AuditRetentionSettings WHERE Slot = 1").SingleAsync(token));
        }, outerToken), context.CancellationToken);
}
