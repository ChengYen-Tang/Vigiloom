using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Clients.Applications;
using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Playwright;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Services;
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
        Guid id = Guid.CreateVersion7();
        ServiceHandler data = new(id);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Observability:Url", "http://observability"); builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<ServiceQueries>().ConfigurePrimaryHttpMessageHandler(() => data);
                services.AddHttpClient<Vigiloom.Web.Services.ReportKeyManagement>().ConfigurePrimaryHttpMessageHandler(() => data);
                services.AddHttpClient<HealthAdmin>().ConfigurePrimaryHttpMessageHandler(() => data);
                services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => new Groups());
            });
        });
        web.UseKestrel(0); web.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + $"/services/{id:D}?listSearch=orders&listFilter=Affected&listPage=3");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        Assert.AreEqual(0, data.ProbeReads);
        await Assertions.Expect(page.GetByText("收集已停止", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("尚無遙測資料", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "P95 延遲" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "健康與遙測" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("#checks dd")).ToHaveTextAsync(["—", "—", "—", "0%"]);
        await page.GetByRole(AriaRole.Link, new() { Name = "7 天", Exact = true }).ClickAsync();
        ILocator panel = page.Locator("#checks");
        await Assertions.Expect(panel.Locator("rect.good")).ToHaveAttributeAsync("width", "302400");
        await Assertions.Expect(panel.Locator("rect.warn")).ToHaveAttributeAsync("x", "302400");
        await Assertions.Expect(panel.Locator("dd")).ToHaveTextAsync(["66.67%", "1", "42:00:00", "75%"]);
        await page.GetByRole(AriaRole.Link, new() { Name = "近期健康檢查" }).ClickAsync();
        await Assertions.Expect(page.GetByText("連線失敗", new() { Exact = true })).ToBeVisibleAsync();
        DateTimeOffset checksEnd = data.LastChecksEnd;
        await panel.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(panel.GetByText("逾時", new() { Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual(checksEnd, data.LastChecksEnd);
        Assert.AreEqual(TimeSpan.FromDays(7), data.LastChecksEnd - data.LastChecksStart);
        await page.GetByRole(AriaRole.Link, new() { Name = "實例", Exact = true }).ClickAsync();
        ILocator evidence = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "orders-1" }).GetByRole(AriaRole.Link, new() { Name = "關聯證據" });
        await evidence.ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "correlated log", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "order request", Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual((data.LastLogFrom, data.LastLogTo), (data.LastTraceFrom, data.LastTraceTo));
        Assert.AreEqual(2, data.ProbeReads);
        Assert.AreEqual(data.InstanceId.ToString("D"), QueryHelpers.ParseQuery(new Uri(page.Url).Query)["evidenceInstance"].ToString());
        Assert.AreEqual(1, data.LastTracePage);
        Assert.IsNull(data.LastTraceId);
        await Assertions.Expect(page.GetByRole(AriaRole.Main).GetByRole(AriaRole.Link, new() { Name = "應用服務" }))
            .ToHaveAttributeAsync("href", "/services?search=orders&health=Affected&page=3");
        ILocator dialog = page.GetByRole(AriaRole.Dialog);
        foreach (string action in new[] { "檢視日誌", "檢視 Trace" })
        {
            await page.GetByRole(AriaRole.Button, new() { Name = action, Exact = true }).ClickAsync();
            await Assertions.Expect(dialog.GetByText(ServiceHandler.TraceId, new() { Exact = true })).ToBeVisibleAsync();
            if (action == "檢視 Trace")
            {
                await Assertions.Expect(dialog.Locator("tbody tr")).ToHaveCountAsync(2);
                await Assertions.Expect(dialog.GetByText("0303030303030303")).ToBeVisibleAsync();
                await Assertions.Expect(dialog.Locator("td.bad")).ToHaveTextAsync("Error");
                await Assertions.Expect(dialog.Locator("dl")).ToContainTextAsync("order request");
                if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidenceDir)
                    await page.ScreenshotAsync(new() { Path = Path.Combine(evidenceDir, "trace-details.png") });
            }
            await dialog.GetByRole(AriaRole.Button, new() { Name = "返回證據" }).ClickAsync();
            await Assertions.Expect(dialog).ToBeHiddenAsync();
        }

        await page.GetByRole(AriaRole.Link, new() { Name = "24 小時", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "24 小時", Exact = true })).ToHaveAttributeAsync("aria-current", "true");
        Assert.AreEqual(TimeSpan.FromDays(1), data.LastTraceTo - data.LastTraceFrom);
        (DateTimeOffset From, DateTimeOffset To) selected = (data.LastTraceFrom, data.LastTraceTo);
        ILocator logs = page.Locator("#logs");
        ILocator traces = page.Locator("#traces");
        await logs.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(logs.GetByText("查詢失敗")).ToBeVisibleAsync();
        await Assertions.Expect(traces.GetByRole(AriaRole.Cell, new() { Name = "order request", Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual(1, data.LastTracePage);
        await logs.GetByRole(AriaRole.Link, new() { Name = "重試" }).ClickAsync();
        await Assertions.Expect(logs.GetByText("第 2 頁")).ToBeVisibleAsync();
        await Assertions.Expect(logs.GetByRole(AriaRole.Cell, new() { Name = "correlated log", Exact = true })).ToBeVisibleAsync();
        await traces.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(traces.GetByText("第 2 頁")).ToBeVisibleAsync();
        await Assertions.Expect(logs.GetByText("第 2 頁")).ToBeVisibleAsync();
        Assert.AreEqual(selected, (data.LastTraceFrom, data.LastTraceTo));
        Assert.AreEqual(selected, (data.LastLogFrom, data.LastLogTo));
        Assert.AreEqual(data.InstanceId.ToString("D"), QueryHelpers.ParseQuery(new Uri(page.Url).Query)["evidenceInstance"].ToString());

        await using IBrowserContext adminContext = await browser.NewContextAsync();
        IPage admin = await adminContext.NewPageAsync();
        await admin.GotoAsync(new Uri(web.ClientOptions.BaseAddress, $"/services/{id:D}?edit=true").AbsoluteUri);
        await admin.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await admin.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await admin.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator editor = admin.GetByRole(AriaRole.Dialog);
        ILocator endpoint = editor.GetByLabel("健康檢查網址");
        await endpoint.FillAsync("https://example.org/health", new() { Timeout = 8000 });
        await editor.GetByLabel("健康檢查方式").SelectOptionAsync("Push");
        await Assertions.Expect(endpoint).ToBeHiddenAsync();
        await Assertions.Expect(endpoint).ToBeDisabledAsync();
        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存" }).ClickAsync();
        await Assertions.Expect(editor).ToHaveCountAsync(0);
        Assert.AreEqual(HealthCollectionMode.Push, data.Saved?.Mode);
        Assert.AreEqual("", data.Saved?.Endpoint);

        string editUrl = new Uri(web.ClientOptions.BaseAddress, $"/services/{id:D}?edit=true").AbsoluteUri;
        data.Targets = [new(Guid.CreateVersion7(), id, null, "", 45, 6, 2, 3, true, "version-1", HealthCollectionMode.Push)];
        await admin.GotoAsync(editUrl);
        await Assertions.Expect(editor.GetByRole(AriaRole.Link, new() { Name = "主動回報金鑰" })).ToBeVisibleAsync();
        await Assertions.Expect(editor.GetByLabel("間隔（秒）")).ToHaveValueAsync("45");
        await editor.GetByLabel("間隔（秒）").FillAsync("60");
        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存" }).ClickAsync();
        await Assertions.Expect(editor).ToHaveCountAsync(0);
        Assert.AreEqual(60, data.Updated?.IntervalSeconds);
        Assert.AreEqual("version-1", data.Updated?.Version);
        Assert.AreEqual(HealthCollectionMode.Push, data.Updated?.Mode);

        data.Targets = [.. data.Targets, new(Guid.CreateVersion7(), id, null, "https://example.org/health", 30, 5, 3, 2, true, "version-2")];
        await admin.GotoAsync(editUrl);
        await Assertions.Expect(editor.GetByText("選擇要修改的檢查")).ToBeVisibleAsync();
        await Assertions.Expect(editor.GetByRole(AriaRole.Button, new() { Name = "儲存" })).ToHaveCountAsync(0);
        await editor.GetByRole(AriaRole.Link, new() { Name = "新增檢查" }).ClickAsync();
        await Assertions.Expect(endpoint).ToBeVisibleAsync();
        await Assertions.Expect(endpoint).ToHaveValueAsync("");
    }, context.CancellationToken);

    private sealed class ServiceHandler(Guid id) : HttpMessageHandler
    {
        public const string TraceId = "01010101010101010101010101010101";
        private readonly TaskCompletionSource evidenceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int evidenceReads;
        public Guid InstanceId { get; } = Guid.CreateVersion7();
        public int ProbeReads { get; private set; }
        public HealthTargetInput? Saved { get; private set; }
        public HealthTargetSnapshot[] Targets { get; set; } = [];
        public HealthTargetInput? Updated { get; private set; }
        public string? LastTraceId { get; private set; }
        public int LastTracePage { get; private set; }
        private int secondPageReads;
        public DateTimeOffset LastTraceFrom { get; private set; }
        public DateTimeOffset LastTraceTo { get; private set; }
        public DateTimeOffset LastLogFrom { get; private set; }
        public DateTimeOffset LastLogTo { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath == $"/internal/v1/services/{id:D}/logs" && query["page"] == "2" &&
                Interlocked.Increment(ref secondPageReads) == 1)
                return new(HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Put && Targets.Length > 0 && uri.AbsolutePath == $"/internal/v1/health-admin/targets/{Targets[0].Id:D}")
            {
                Updated = (await request.Content!.ReadFromJsonAsync<UpdateHealthTargetCommand>(cancellationToken: token))?.Input;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HealthTargetResult(HealthTargetStatus.Saved)) };
            }
            if (uri.AbsolutePath == "/internal/v1/health-admin/targets")
            {
                await Task.Yield();
                if (request.Method == HttpMethod.Get)
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(Targets) };
                CreateHealthTargetCommand? command = await request.Content!.ReadFromJsonAsync<CreateHealthTargetCommand>(cancellationToken: token);
                Saved = command?.Input.Settings;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HealthTargetResult(HealthTargetStatus.Saved)) };
            }
            object data = uri.AbsolutePath.TrimEnd('/') switch
            {
                string path when path == $"/internal/v1/services/{id:D}/report-key" => new ManagedServiceSummary(id, "Orders", "prod", null, "version-1"),
                string path when path == $"/internal/v1/services/{id:D}" => new ServiceDetailsDto(id, "Orders", "orders", "test", "prod", now, true, null, null, null, now),
                string path when path == $"/internal/v1/health/{id:D}/status" => new ServiceHealthStatus(ServiceHealthState.Unknown, 0, 0),
                string path when path == $"/internal/v1/health/{id:D}/history" => History(query),
                string path when path == $"/internal/v1/services/{id:D}/http-metrics" => new ServiceHttpMetrics("Missing", null, null, null, null, null),
                string path when path == $"/internal/v1/services/{id:D}/health-observations" => Checks(query),
                string path when path == $"/internal/v1/services/{id:D}/instances" => new ServiceInstancePage([new(InstanceId, "orders-1", now, false)], false),
                string path when path == $"/internal/v1/services/{id:D}/logs" => await LogsAsync(query, now, token),
                string path when path == $"/internal/v1/services/{id:D}/traces" => await TracesAsync(query, now, token),
                _ => throw new InvalidOperationException($"Unexpected application request {uri.AbsolutePath}.")
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        }

        public DateTimeOffset LastChecksEnd { get; private set; }
        public DateTimeOffset LastChecksStart { get; private set; }

        private static ServiceHealthHistory History(Dictionary<string, StringValues> query)
        {
            DateTimeOffset start = DateTimeOffset.Parse(query["from"].ToString(), CultureInfo.InvariantCulture);
            DateTimeOffset end = DateTimeOffset.Parse(query["to"].ToString(), CultureInfo.InvariantCulture);
            if (end - start == TimeSpan.FromHours(1)) return new([new(start, end, ServiceHealthState.Unknown, 1)], null, 0);
            TimeSpan part = (end - start) / 8;
            return new([
                new(start, start + part * 4, ServiceHealthState.Healthy, 0),
                new(start + part * 4, start + part * 5, ServiceHealthState.Degraded, 0),
                new(start + part * 5, start + part * 6, ServiceHealthState.Unhealthy, 0),
                new(start + part * 6, end, ServiceHealthState.Unknown, 1)
            ], 2d / 3, .75);
        }

        private HealthObservationPage Checks(Dictionary<string, StringValues> query)
        {
            ProbeReads++;
            LastChecksStart = DateTimeOffset.Parse(query["from"].ToString(), CultureInfo.InvariantCulture);
            LastChecksEnd = DateTimeOffset.Parse(query["to"].ToString(), CultureInfo.InvariantCulture);
            bool first = query["page"] == "1";
            DateTimeOffset observed = LastChecksEnd.AddMinutes(first ? -1 : -2);
            return new([new(id, first ? HealthCheckObservationKind.TransportError : HealthCheckObservationKind.Timeout, observed, observed)], first);
        }

        private async Task<ServiceEvidencePage<ServiceLogEvidence>> LogsAsync(Dictionary<string, StringValues> query, DateTimeOffset now, CancellationToken token)
        {
            LastTraceId = query.TryGetValue("traceId", out StringValues value) ? value.ToString() : null;
            (LastLogFrom, LastLogTo) = Range(query);
            await WaitForEvidenceAsync(token);
            ServiceLogEvidence log = new(now, now, true, false, null, "info", "correlated log", false, TraceId, "0202020202020202") { ReceivedTimeApproximate = true };
            return new([log], query["page"] == "1", false) { Incomplete = true };
        }

        private async Task<ServiceEvidencePage<ServiceTraceEvidence>> TracesAsync(Dictionary<string, StringValues> query, DateTimeOffset now, CancellationToken token)
        {
            LastTracePage = int.Parse(query["page"].ToString(), CultureInfo.InvariantCulture);
            (LastTraceFrom, LastTraceTo) = Range(query);
            await WaitForEvidenceAsync(token);
            return new([
                new(now.AddMilliseconds(-80), now, now, InstanceId, "payment", "Error", TraceId, "0303030303030303", "0202020202020202"),
                new(now.AddMilliseconds(-100), now, now, InstanceId, "order request", "ok", TraceId, "0202020202020202", null)
            ], LastTracePage == 1, false);
        }

        private Task WaitForEvidenceAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref evidenceReads) == 2) evidenceStarted.TrySetResult();
            return evidenceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        private static (DateTimeOffset From, DateTimeOffset To) Range(Dictionary<string, StringValues> query) =>
            (DateTimeOffset.Parse(query["from"].ToString(), CultureInfo.InvariantCulture), DateTimeOffset.Parse(query["to"].ToString(), CultureInfo.InvariantCulture));
    }

    private sealed class Groups : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ServiceGroupLinkPage([new(Guid.CreateVersion7(), "Associated group")], false)) });
    }
}
