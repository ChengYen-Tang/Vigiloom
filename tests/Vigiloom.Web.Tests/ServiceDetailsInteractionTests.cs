using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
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
    public Task ReaderCanFollowTraceToRelatedLog() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var id = Guid.CreateVersion7(); var data = new Details(id);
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
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await page.RouteAsync("**/api/v1/service-details/**", async route =>
        {
            var uri = new Uri(route.Request.Url);
            object? value = uri.AbsolutePath switch
            {
                var path when path.EndsWith("/traces", StringComparison.Ordinal) => await data.GetTracesAsync(id, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, 1, token),
                var path when path.EndsWith("/logs", StringComparison.Ordinal) => await data.GetLogsAsync(id, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, 1, QueryHelpers.ParseQuery(uri.Query).TryGetValue("traceId", out var trace) ? trace.FirstOrDefault() : null, token),
                var path when path.EndsWith("/instances", StringComparison.Ordinal) => await data.GetInstancesAsync(id, 1, token),
                var path when path.EndsWith("/http-metrics", StringComparison.Ordinal) => await data.GetHttpMetricsAsync(id,
                    DateTimeOffset.Parse(QueryHelpers.ParseQuery(uri.Query)["from"].ToString()),
                    DateTimeOffset.Parse(QueryHelpers.ParseQuery(uri.Query)["to"].ToString()), token),
                var path when path.EndsWith($"/{id:D}/", StringComparison.Ordinal) => await data.GetServiceAsync(id, token),
                _ => null
            };
            if (value is null) await route.FulfillAsync(new() { Status = 404 });
            else await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(value) });
        });
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + $"/services/{id:D}");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        var overview = page.Locator(".service-overview[data-runtime='Server'][data-interactive='true']");
        await overview.WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Link, new() { Name = "Associated group", Exact = true }).WaitForAsync();
        await overview.GetByText("正在載入 HTTP 指標…", new() { Exact = true }).WaitForAsync();
        await data.FirstMetricsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        await overview.Locator(".health-timeline button").First.ClickAsync();
        await overview.GetByText("correlated log", new() { Exact = true }).WaitForAsync();
        await Assertions.Expect(overview.Locator("#evidence-heading")).ToBeFocusedAsync();
        await data.FirstMetricsCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var intervalRange = (data.LastLogFrom, data.LastLogTo);
        Assert.AreEqual(TimeSpan.FromMinutes(1), intervalRange.LastLogTo - intervalRange.LastLogFrom);
        await overview.GetByRole(AriaRole.Button, new() { Name = "查看 Traces" }).ClickAsync();
        await overview.GetByText("order request", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual(intervalRange, (data.LastTraceFrom, data.LastTraceTo));
        await overview.GetByRole(AriaRole.Button, new() { Name = "下一頁", Exact = true }).Last.ClickAsync();
        await Assertions.Expect(overview.GetByText("第 2 頁", new() { Exact = true })).ToBeVisibleAsync();
        var traceRange = (data.LastTraceFrom, data.LastTraceTo);
        await overview.GetByRole(AriaRole.Button, new() { Name = "查看相關 Logs" }).ClickAsync();
        await overview.GetByText("correlated log", new() { Exact = true }).WaitForAsync();
        await Assertions.Expect(overview.GetByText("接收時間（僅知分鐘）", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(overview.GetByText("所選時段的診斷資料可能不完整。", new() { Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual(Details.TraceId, data.LastTraceId);
        await overview.GetByRole(AriaRole.Button, new() { Name = "返回追蹤" }).ClickAsync();
        await overview.GetByText("order request", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual(2, data.LastTracePage);
        Assert.AreEqual(traceRange, (data.LastTraceFrom, data.LastTraceTo));
        await overview.GetByRole(AriaRole.Button, new() { Name = "查看相關 Logs" }).ClickAsync();
        await overview.GetByText("correlated log", new() { Exact = true }).WaitForAsync();
        await overview.GetByRole(AriaRole.Button, new() { Name = "查看同時段所有日誌" }).ClickAsync();
        await overview.GetByRole(AriaRole.Button, new() { Name = "查看同時段所有日誌" }).WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        Assert.IsNull(data.LastTraceId);
        Assert.AreEqual(traceRange, (data.LastLogFrom, data.LastLogTo));
        await overview.GetByLabel("開始時間（UTC）").FillAsync("2026-11-02T00:00");
        await overview.GetByLabel("結束時間（UTC）").FillAsync("2026-11-01T00:00");
        await overview.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await overview.GetByText("請選擇有效的 UTC 時間範圍：開始須早於結束，最多 366 天。", new() { Exact = true }).WaitForAsync();
        await overview.GetByRole(AriaRole.Button, new() { Name = "最近 7 天" }).ClickAsync();
        await Assertions.Expect(overview.GetByRole(AriaRole.Button, new() { Name = "最近 7 天" })).ToHaveAttributeAsync("aria-pressed", "true");
        Assert.AreEqual(TimeSpan.FromDays(7), data.LastMetricTo - data.LastMetricFrom);
        Assert.AreEqual(data.LastMetricFrom.UtcDateTime, DateTime.Parse(await overview.GetByLabel("開始時間（UTC）").InputValueAsync()));
        Assert.AreEqual(data.LastMetricTo.UtcDateTime, DateTime.Parse(await overview.GetByLabel("結束時間（UTC）").InputValueAsync()));
        Assert.AreEqual(0, await overview.GetByRole(AriaRole.Link, new() { Name = "管理部署關聯" }).CountAsync());
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        var wasm = page.Locator(".service-overview[data-runtime='WebAssembly'][data-interactive='true']");
        await wasm.WaitForAsync(new() { Timeout = 60000 });
        await wasm.GetByRole(AriaRole.Button, new() { Name = "查看 Traces" }).ClickAsync();
        await wasm.GetByText("order request", new() { Exact = true }).WaitForAsync();
        await wasm.GetByRole(AriaRole.Button, new() { Name = "查看相關 Logs" }).ClickAsync();
        await wasm.GetByText("correlated log", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual(Details.TraceId, data.LastTraceId);
        await wasm.GetByRole(AriaRole.Button, new() { Name = "最近 1 小時" }).ClickAsync();
        await Assertions.Expect(wasm.GetByRole(AriaRole.Button, new() { Name = "最近 1 小時" })).ToHaveAttributeAsync("aria-pressed", "true");
        Assert.AreEqual(TimeSpan.FromHours(1), data.LastMetricTo - data.LastMetricFrom);
        Assert.AreEqual(data.LastMetricFrom.UtcDateTime, DateTime.Parse(await wasm.GetByLabel("開始時間（UTC）").InputValueAsync()));
        Assert.AreEqual(data.LastMetricTo.UtcDateTime, DateTime.Parse(await wasm.GetByLabel("結束時間（UTC）").InputValueAsync()));
    }, context.CancellationToken);

    private sealed class ServiceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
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
        public DateTimeOffset LastMetricFrom { get; private set; }
        public DateTimeOffset LastMetricTo { get; private set; }
        public TaskCompletionSource FirstMetricsStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstMetricsCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ServiceDetailsDto?> GetServiceAsync(Guid id, CancellationToken token) { var now = DateTimeOffset.UtcNow; return Task.FromResult<ServiceDetailsDto?>(new(service, "Orders", "orders", "test", "prod", now, false, false, null, null, null, now)); }
        public Task<ServiceInstancePage?> GetInstancesAsync(Guid id, int page, CancellationToken token) => Task.FromResult<ServiceInstancePage?>(new([], false));
        public Task<DeploymentLinkPage?> GetDeploymentsAsync(Guid id, int page, CancellationToken token) => Task.FromResult<DeploymentLinkPage?>(new([], false));
        public Task<ServiceHealthStatus?> GetHealthAsync(Guid id, CancellationToken token) => Task.FromResult<ServiceHealthStatus?>(new(ServiceHealthState.Unknown, 0, 0));
        public Task<HealthObservationPage> GetHealthEvidenceAsync(Guid id, int page, CancellationToken token) => Task.FromResult(new HealthObservationPage([], false));
        public Task<ServiceHealthHistory?> GetHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
            Task.FromResult<ServiceHealthHistory?>(new([new(from.AddMinutes(1), from.AddMinutes(2), ServiceHealthState.Unhealthy, 0)], null, 1));
        public async Task<ServiceHttpMetrics> GetHttpMetricsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
        {
            LastMetricFrom = from; LastMetricTo = to;
            if (FirstMetricsStarted.TrySetResult())
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) FirstMetricsCancelled.TrySetResult(); }
            }
            return new ServiceHttpMetrics("Missing", null, null, null, null, null);
        }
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
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new ServiceEvidencePage<ServiceTraceEvidence>([new(now, now, now, null, "order request", "ok", TraceId, "0202020202020202", null)], page == 1, false));
        }
    }
}
