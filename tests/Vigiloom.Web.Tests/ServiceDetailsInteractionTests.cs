using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Groups;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Tests.Fixtures;
using ServiceDetailsDto = Vigiloom.Contracts.Services.ServiceDetails;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class ServiceDetailsInteractionTests(TestContext context)
{
    [TestMethod]
    public Task ReaderCanOpenRelatedLogsAndTracesForAService() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Guid id = Guid.CreateVersion7(); Details data = new(id);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Observability:Url", "http://observability"); builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IServiceDetailsClient>(); services.AddSingleton<IServiceDetailsClient>(data);
                services.AddHttpClient<ServiceQueries>().ConfigurePrimaryHttpMessageHandler(() => new ServiceHandler(id));
                services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => new Groups());
            });
        });
        web.UseKestrel(0); web.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + $"/services/{id:D}");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "相關事件", Exact = true }).First.ClickAsync();
        await Assertions.Expect(page.GetByText("correlated log", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("order request", new() { Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual((data.LastLogFrom, data.LastLogTo), (data.LastTraceFrom, data.LastTraceTo));
        Assert.AreEqual(1, data.LastTracePage);
        Assert.IsNull(data.LastTraceId);
    }, context.CancellationToken);

    private sealed class ServiceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ServiceDetailsDto(id, "Orders", "orders", "test", "prod", now, false, false, null, null, null, now)) });
        }
    }
    private sealed class Groups : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ServiceGroupLinkPage([new(Guid.CreateVersion7(), "Associated group")], false)) });
    }
    private sealed class Details(Guid service) : IServiceDetailsClient
    {
        public const string TraceId = "01010101010101010101010101010101";
        public string? LastTraceId { get; private set; }
        public int LastTracePage { get; private set; }
        public DateTimeOffset LastTraceFrom { get; private set; }
        public DateTimeOffset LastTraceTo { get; private set; }
        public DateTimeOffset LastLogFrom { get; private set; }
        public DateTimeOffset LastLogTo { get; private set; }
        public Task<ServiceDetailsDto?> GetServiceAsync(Guid id, CancellationToken token) { DateTimeOffset now = DateTimeOffset.UtcNow; return Task.FromResult<ServiceDetailsDto?>(new(service, "Orders", "orders", "test", "prod", now, false, false, null, null, null, now)); }
        public Task<ServiceInstancePage?> GetInstancesAsync(Guid id, int page, CancellationToken token) => Task.FromResult<ServiceInstancePage?>(new([], false));
        public Task<DeploymentLinkPage?> GetDeploymentsAsync(Guid id, int page, CancellationToken token) => Task.FromResult<DeploymentLinkPage?>(new([], false));
        public Task<ServiceHealthStatus?> GetHealthAsync(Guid id, CancellationToken token) => Task.FromResult<ServiceHealthStatus?>(new(ServiceHealthState.Unknown, 0, 0));
        public Task<HealthObservationPage> GetHealthEvidenceAsync(Guid id, int page, CancellationToken token) => Task.FromResult(new HealthObservationPage([], false));
        public Task<ServiceHealthHistory?> GetHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
            Task.FromResult<ServiceHealthHistory?>(new([new(from.AddMinutes(1), from.AddMinutes(2), ServiceHealthState.Unhealthy, 0)], null, 1));
        public Task<ServiceHttpMetrics> GetHttpMetricsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
            Task.FromResult(new ServiceHttpMetrics("Missing", null, null, null, null, null));
        public Task<ServiceEvidencePage<ServiceLogEvidence>> GetLogsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, int page, string? traceId, CancellationToken token)
        {
            LastTraceId = traceId; LastLogFrom = from; LastLogTo = to; DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceLogEvidence log = new(now, now, true, false, null, "info", "correlated log", false, TraceId, "0202020202020202")
            {
                ReceivedTimeApproximate = true
            };
            return Task.FromResult(new ServiceEvidencePage<ServiceLogEvidence>([log], false, false) { Incomplete = true });
        }
        public Task<ServiceEvidencePage<ServiceTraceEvidence>> GetTracesAsync(Guid id, DateTimeOffset from, DateTimeOffset to, int page, CancellationToken token)
        {
            LastTracePage = page; LastTraceFrom = from; LastTraceTo = to;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Task.FromResult(new ServiceEvidencePage<ServiceTraceEvidence>([new(now, now, now, null, "order request", "ok", TraceId, "0202020202020202", null)], page == 1, false));
        }
    }
}
