extern alias NetworkHost;
using Hangfire;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using NetworkHost::Vigiloom.Network.Application.SpeedTests;
using NetworkHost::Vigiloom.Network.Persistence;
using SpeedRun = NetworkHost::Vigiloom.Network.Domain.SpeedTests.SpeedRun;
using Vigiloom.Testing.SpeedTests;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class SpeedJourneyTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public Task ScheduledMeasurementAppearsInHistory() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDatabase, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(identityDatabase.ConnectionString, token);
        GlobalConfiguration.Configuration.UseNoOpLogProvider();
        await HangfireSchemaInstaller.InstallAsync(database.ConnectionString, token);
        DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
        await using (NetworkDbContext db = new(new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options))
            await db.Database.MigrateAsync(token);
        using WebApplicationFactory<NetworkHost::Program> network = new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("ConnectionStrings:Network", database.ConnectionString);
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.UseSetting("Temporal:EnableNetworkWorker", "false");
            builder.ConfigureTestServices(services =>
            {
                foreach (ServiceDescriptor? item in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    x.ImplementationType?.Name is "WorkDispatcher" or "PingWorker" or "NetworkDiagnosticsPublisher").ToArray()) services.Remove(item);
                services.AddSingleton<IHttpMessageHandlerFactory>(new ControlledPhaseFactory(new ControlledPhaseHandler()));
                services.RemoveAll<ISpeedProbe>();
                services.AddScoped<ISpeedProbe>(provider => new SpeedtestNetProbe(
                    provider.GetRequiredService<IHttpMessageHandlerFactory>(), 2_000, 4, defaultMultiServer: true));
            });
        });
        network.UseKestrel(0);
        using HttpClient networkClient = network.CreateClient();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Network:Url", networkClient.BaseAddress!.ToString());
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Observability:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
        });
        web.UseKestrel(0);
        web.StartServer();

        {
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            IPage page = await browser.NewPageAsync();
            string baseUrl = web.ClientOptions.BaseAddress.ToString().TrimEnd('/');
            await page.GotoAsync(baseUrl + "/settings/speed-tests");
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Heading, new() { Name = "測速排程與保存", Exact = true }).WaitForAsync();
            IDbContextFactory<NetworkDbContext> contexts = network.Services.GetRequiredService<IDbContextFactory<NetworkDbContext>>();
            await using (NetworkDbContext db = await contexts.CreateDbContextAsync(token))
                await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedSettings SET NextAutomaticAt = DATEADD(minute,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE Name=N'central'", token);
            await using AsyncServiceScope scope = network.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SpeedQueue>().RequestAsync(Guid.CreateVersion7(), token);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            Guid id;
            while (true)
            {
                await using NetworkDbContext db = await contexts.CreateDbContextAsync(deadline.Token);
                SpeedRun run = await db.SpeedRuns.AsNoTracking().SingleAsync(deadline.Token);
                if (run.State is not (SpeedTestState.Queued or SpeedTestState.Running))
                {
                    Assert.AreEqual(SpeedTestState.Success, run.State, $"Diagnostic: {run.DiagnosticCode}");
                    Assert.IsTrue(run.DownloadMbps is double download && double.IsFinite(download) && download > 0);
                    Assert.IsTrue(run.UploadMbps is double upload && double.IsFinite(upload) && upload > 0);
                    Assert.IsTrue(run.Bytes is > 0);
                    id = run.Id;
                    break;
                }
                await Task.Delay(250, deadline.Token);
            }
            await page.GotoAsync(baseUrl + "/speed-tests/" + id.ToString("D"));
            await page.GetByRole(AriaRole.Dialog).GetByText("已完成", new() { Exact = true }).WaitForAsync();
            Assert.Contains("Example", await page.Locator("main").InnerTextAsync());
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
            ILocator row = page.Locator("main table tbody tr").First;
            await row.WaitForAsync();
            Assert.Contains(id.ToString("D"), (await row.GetByRole(AriaRole.Link).GetAttributeAsync("href"))!);
            Assert.EndsWith($"#run-{id:D}", page.Url);
            await Assertions.Expect(row.GetByRole(AriaRole.Link)).ToBeInViewportAsync();
        }
    }, outerToken), TestContext.CancellationToken);
}
