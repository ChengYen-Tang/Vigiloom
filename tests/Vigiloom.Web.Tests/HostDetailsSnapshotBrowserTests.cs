extern alias ResourcesHost;
extern alias SecurityHost;
using Vigiloom.Infrastructure.Clients.Activity;

using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using System.Text.RegularExpressions;
using Vigiloom.Contracts.Intelligence;
using SecurityHost::Vigiloom.Security.Domain.Detection;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using Vigiloom.Web.Tests.Fixtures;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class HostDetailsSnapshotBrowserTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task ReaderCanInspectMetricsAndPageHostLogs() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid deviceId = Guid.CreateVersion7(); SnapshotClient data = new();
        using WebApplicationFactory<Program> factory = CreateSnapshotFactory(identity.Address, data, deviceId);
        factory.UseKestrel(Environment.GetEnvironmentVariable("VIGILOOM_VISUAL_QA") == "1" ? 5043 : 0); factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        string destination = $"/devices/{deviceId:D}?listSearch=lab%20%26%20host&listFilter=Unreachable&listPage=2";
        await page.GotoAsync(new Uri(factory.ClientOptions.BaseAddress, $"/account/login?ReturnUrl={Uri.EscapeDataString(destination)}").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator host = page.Locator(".host-workspace");
        await Assertions.Expect(host.GetByRole(AriaRole.Heading, new() { Name = "CPU 使用率", Exact = true })).ToBeVisibleAsync();
        ILocator cpuCard = host.Locator(".stat").Filter(new() { HasText = "CPU 使用率" });
        await Assertions.Expect(cpuCard.GetByText("15 %", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(cpuCard.Locator("meter")).ToHaveAttributeAsync("value", "15");
        ILocator cpuMarker = host.GetByRole(AriaRole.Img, new() { Name = "CPU 使用率", Exact = true })
            .Locator("svg > g path[fill]:not([fill='none'])");
        await Assertions.Expect(cpuMarker).ToBeVisibleAsync();
        ILocator disks = host.GetByRole(AriaRole.Table, new() { Name = "磁碟空間" }).Locator("tbody tr");
        await Assertions.Expect(disks.Locator("th")).ToHaveTextAsync(new[] { "/", "/boot", "/data", "/mnt/long-volume-name-without-a-matching-sample" });
        await Assertions.Expect(disks.First.Locator("meter")).ToHaveAttributeAsync("value", "20");
        await Assertions.Expect(disks.First.Locator("strong")).ToHaveTextAsync("80.0 GiB");
        await Assertions.Expect(disks.Nth(1).Locator("strong")).ToHaveTextAsync("0.0 MiB");
        await Assertions.Expect(disks.Nth(1).Locator("td").Last).ToHaveTextAsync("96.0 MiB");
        await Assertions.Expect(disks.Nth(2).Locator("meter")).ToHaveAttributeAsync("value", "60");
        await Assertions.Expect(disks.Nth(2).Locator("strong")).ToHaveTextAsync("40.0 GiB");
        await Assertions.Expect(disks.Last.Locator("meter")).ToHaveCountAsync(0);
        await Assertions.Expect(disks.Last.Locator("strong")).ToHaveTextAsync("—");
        await Assertions.Expect(disks.Last.Locator("td").Last).ToHaveTextAsync("100.0 GiB");
        ILocator traffic = host.Locator(".host-traffic");
        await Assertions.Expect(traffic.Locator("summary")).ToHaveTextAsync("Ethernet");
        await Assertions.Expect(traffic.Locator(".traffic-identity")).ToContainTextAsync("02:00:00:00:00:01");
        await Assertions.Expect(traffic.Locator(".traffic-identity")).ToContainTextAsync("192.0.2.5");
        await Assertions.Expect(traffic.Locator(".traffic-identity")).ToContainTextAsync("2001:db8::5");
        await Assertions.Expect(traffic.Locator("thead th").First).ToHaveTextAsync("Mbps");
        await Assertions.Expect(traffic.Locator("tbody td")).ToHaveTextAsync(new[] { "8", "2", "5", "1", "10", "2", "0", "—" });
        await Assertions.Expect(traffic.GetByRole(AriaRole.Img, new() { Name = "網路流量" })).ToBeVisibleAsync();
        string? capture = Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR");
        if (capture is not null) await traffic.ScreenshotAsync(new() { Path = Path.Combine(capture, "traffic.png") });
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await host.Locator(".host-disks").EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth"));
        Assert.IsTrue(await traffic.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth"));
        if (capture is not null) await traffic.ScreenshotAsync(new() { Path = Path.Combine(capture, "traffic-phone.png") });
        await traffic.Locator("summary").ClickAsync();
        await traffic.GetByRole(AriaRole.Link, new() { Name = "Wi-Fi" }).ClickAsync();
        await Assertions.Expect(traffic.Locator("summary")).ToHaveTextAsync("Wi-Fi");
        await Assertions.Expect(traffic.Locator(".traffic-latest td")).ToHaveTextAsync(new[] { "16", "—" });
        await Assertions.Expect(traffic.Locator("thead th").First).ToHaveTextAsync("Kbps");
        await page.SetViewportSizeAsync(1280, 844);
        await Assertions.Expect(host.GetByRole(AriaRole.Link, new() { Name = "設備與主機" }))
            .ToHaveAttributeAsync("href", "/devices?search=lab%20%26%20host&status=Unreachable&page=2");
        await Assertions.Expect(host.GetByRole(AriaRole.Link, new() { Name = "Ping 歷史", Exact = true }))
            .ToHaveAttributeAsync("href", $"/devices/{deviceId:D}?tab=ping&listSearch=lab%20%26%20host&listFilter=Unreachable&listPage=2");
        await Assertions.Expect(host.Locator("figure.time-series-chart")).ToHaveCountAsync(2);
        Assert.AreEqual(0, await host.GetByRole(AriaRole.Link, new() { Name = "調整閾值" }).CountAsync());
        ILocator range = host.Locator(".actions .navigation-select summary");
        await range.ClickAsync();
        await host.GetByRole(AriaRole.Link, new() { Name = "過去 12 小時", Exact = true }).ClickAsync();
        await Assertions.Expect(range).ToHaveTextAsync("過去 12 小時");
        Assert.AreEqual((TimeSpan.FromHours(12), 300), data.AggregateRequest);
        await range.ClickAsync();
        await host.GetByRole(AriaRole.Link, new() { Name = "過去 24 小時", Exact = true }).ClickAsync();
        await Assertions.Expect(range).ToHaveTextAsync("過去 24 小時");
        await Assertions.Expect(host.Locator("figure.time-series-chart")).ToHaveCountAsync(2);
        Assert.AreEqual((TimeSpan.FromHours(24), 300), data.AggregateRequest);
        await Assertions.Expect(cpuMarker).ToBeVisibleAsync();
        await Assertions.Expect(traffic.Locator("summary")).ToHaveTextAsync("Wi-Fi");
        data.ReceiveUnavailable = true;
        await page.ReloadAsync();
        await Assertions.Expect(traffic.GetByRole(AriaRole.Status)).ToContainTextAsync("無法取得完整流量趨勢");
        await Assertions.Expect(traffic.Locator(".traffic-latest td")).ToHaveTextAsync(new[] { "16", "—" });
        data.ReceiveUnavailable = false;
        data.MetricsUnavailable = true;
        await page.ReloadAsync();
        await Assertions.Expect(host.GetByRole(AriaRole.Alert)).ToContainTextAsync("暫時無法讀取主機效能");
        await Assertions.Expect(host.Locator("figure.time-series-chart")).ToHaveCountAsync(0);
        data.MetricsUnavailable = false;
        await VerifyRuntimeAsync(page, host, data, factory.ClientOptions.BaseAddress, capture);

        TaskCompletionSource logsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        data.LogGate = logsReady.Task;
        try
        {
            await host.GetByRole(AriaRole.Link, new() { Name = "日誌", Exact = true }).ClickAsync();
            await Assertions.Expect(host.GetByText("正在讀取日誌…")).ToBeVisibleAsync();
            await Assertions.Expect(host.GetByText("找不到設備")).ToHaveCountAsync(0);
        }
        finally { logsReady.TrySetResult(); }
        await Assertions.Expect(host.GetByText("latest log", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(host.GetByText("正在讀取日誌…")).ToHaveCountAsync(0);
        await page.SetViewportSizeAsync(390, 844);
        ILocator grid = host.Locator(".log-grid");
        await Assertions.Expect(grid).ToBeVisibleAsync();
        Assert.IsTrue(await grid.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth"));
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "host-logs-mobile.png"), FullPage = true });
        ILocator tree = host.Locator("#log-tree-options");
        await Assertions.Expect(tree).ToBeHiddenAsync();
        await host.Locator("#log-tree-switch").PressAsync("Space");
        await Assertions.Expect(tree).ToBeVisibleAsync();
        ILocator windows = tree.Locator("details").Filter(new() { HasText = "Windows 記錄" });
        await Assertions.Expect(windows).ToHaveJSPropertyAsync("open", true);
        await windows.Locator("summary").ClickAsync();
        await host.Locator("label[for=log-tree-switch]").ClickAsync();
        await Assertions.Expect(tree).ToBeHiddenAsync();
        data.LatestLog = "new log";
        factory.Services.GetRequiredService<ChangeSignals>().Mark(ChangeArea.Resources);
        await Assertions.Expect(host.GetByText("new log", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = 10000 });
        await Assertions.Expect(windows).ToHaveJSPropertyAsync("open", false);
        data.LatestLog = "latest log";
        (DateTimeOffset start, DateTimeOffset end) = data.LogRange;
        Assert.AreEqual(TimeSpan.FromHours(24), end - start);
        ILocator pages = host.Locator(".log-pages");
        await Assertions.Expect(pages.GetByText("第 1 / 3 頁")).ToBeVisibleAsync();
        await host.GetByRole(AriaRole.Link, new() { Name = "下一頁", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("older log", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(pages.Locator("[aria-current=page]")).ToHaveTextAsync("2");
        await pages.GetByRole(AriaRole.Link, new() { Name = "上一頁" }).ClickAsync();
        await Assertions.Expect(host.GetByText("latest log", new() { Exact = true })).ToBeVisibleAsync();
        await pages.GetByRole(AriaRole.Link, new() { Name = "3", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("oldest log", new() { Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual((start, end), data.LogRange);
        await Assertions.Expect(pages.Locator("[rel=next]")).ToHaveCountAsync(0);
        await host.GetByText("進階篩選", new() { Exact = true }).ClickAsync();
        await host.GetByLabel("事件 ID").FillAsync("1");
        await host.GetByLabel("程序", new() { Exact = true }).FillAsync("agent.exe");
        await host.GetByRole(AriaRole.Button, new() { Name = "搜尋", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByRole(AriaRole.Table).GetByText("資訊", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(host.GetByText("agent.exe", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(host.GetByRole(AriaRole.Link, new() { Name = "設備與主機" }))
            .ToHaveAttributeAsync("href", "/devices?search=lab%20%26%20host&status=Unreachable&page=2");
        await Assertions.Expect(pages).ToHaveCountAsync(0);
        Assert.DoesNotContain("logPage=", page.Url);
        await host.GetByRole(AriaRole.Link, new() { Name = "agent.exe", Exact = true }).ClickAsync();
        ILocator dialog = page.GetByRole(AriaRole.Region, new() { Name = "日誌詳細資料" });
        await dialog.GetByText("詳細資料", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("Image", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(dialog.GetByText("<Event />")).ToBeHiddenAsync();
        await dialog.GetByText("原始 XML").ClickAsync();
        await Assertions.Expect(dialog.GetByText("<Event />")).ToBeVisibleAsync();
        await dialog.GetByRole(AriaRole.Link, new() { Name = "關閉" }).ClickAsync();
        await Assertions.Expect(host.GetByLabel("程序", new() { Exact = true })).ToHaveValueAsync("agent.exe");

        await page.GotoAsync(new Uri(factory.ClientOptions.BaseAddress, $"/devices/{deviceId:D}/vulnerabilities?listSearch=lab&listPage=2").ToString());
        ILocator findings = page.Locator("dialog[data-workspace-dialog]");
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("High");
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("待修補");
        await Assertions.Expect(findings.Locator(".workspace-dialog-close")).ToHaveAttributeAsync("href", $"/devices/{deviceId:D}?tab=security&listSearch=lab&listPage=2");
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } folder)
        {
            await page.SetViewportSizeAsync(390, 844);
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, "findings-phone.png") });
            await page.SetViewportSizeAsync(1280, 844);
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, "findings-wide.png") });
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task WindowsPatchEvidenceSurvivesPaging() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid deviceId = Guid.CreateVersion7();
        using WebApplicationFactory<Program> factory = CreateSnapshotFactory(identity.Address, new SnapshotClient(), deviceId);
        factory.UseKestrel(0);
        factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IPage page = await browser.NewPageAsync();
        string destination = $"/devices/{deviceId:D}/vulnerabilities?search=WIN-";
        int requests = 0;
        await page.RouteAsync($"**/api/v1/devices/{deviceId:D}/vulnerabilities/*/advisory", route =>
        {
            int number = Interlocked.Increment(ref requests);
            return number == 2 ? route.FulfillAsync(new() { Status = 503 }) :
                route.FulfillAsync(new() { Json = new
                {
                    advisoryId = number == 1 ? "CVE-2025-1234" : "WIN-2",
                    title = "Example component",
                    description = number == 1 ? "The service may become unavailable when it processes an invalid document." : "<em>Example</em>",
                    action = "Apply the vendor update.", source = "Microsoft · CISA KEV", cvss = 6.5
                } });
        });
        await page.GotoAsync(new Uri(factory.ClientOptions.BaseAddress, $"/account/login?ReturnUrl={Uri.EscapeDataString(destination)}").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator findings = page.Locator("dialog[data-workspace-dialog]");
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("KB5143582");
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("已修補");
        await Assertions.Expect(findings.Locator("tbody tr").Last).ToContainTextAsync("需要人工確認");
        Assert.AreEqual(0, requests);
        await findings.Locator("[data-detail-open]").First.ClickAsync();
        ILocator detail = findings.Locator("dialog[open]");
        await Assertions.Expect(detail).ToContainTextAsync("KB5143582 取代 KB5066586");
        await Assertions.Expect(detail).ToContainTextAsync("Example component");
        await Assertions.Expect(detail).ToContainTextAsync("The service may become unavailable");
        await Assertions.Expect(detail.Locator("[data-score]")).ToHaveTextAsync("6.5");
        await Assertions.Expect(detail.Locator("[data-guidance]")).ToContainTextAsync("Apply the vendor update.");
        await Assertions.Expect(detail.Locator(".advisory-links a")).ToHaveCountAsync(2);
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await detail.EvaluateAsync<bool>("d => d.scrollWidth <= d.clientWidth + 1"));
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } mobile)
            await page.ScreenshotAsync(new() { Path = Path.Combine(mobile, "advisory-phone.png") });
        await page.SetViewportSizeAsync(1280, 800);
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } folder)
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, "windows-kb.png"), Animations = ScreenshotAnimations.Disabled });
        await detail.Locator("[data-detail-close]").First.ClickAsync();
        await findings.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("WIN-2");
        await findings.Locator("[data-detail-open]").First.ClickAsync();
        await Assertions.Expect(detail).ToContainTextAsync("更新要求重新啟動");
        await Assertions.Expect(detail.Locator("[data-error]")).ToBeVisibleAsync();
        await detail.Locator("[data-detail-close]").First.ClickAsync();
        await findings.Locator("[data-detail-open]").First.ClickAsync();
        await Assertions.Expect(detail).ToContainTextAsync("Example component");
        await Assertions.Expect(detail).ToContainTextAsync("<em>Example</em>");
        await Assertions.Expect(detail.Locator("[data-field=description] em")).ToHaveCountAsync(0);
        Assert.AreEqual(3, requests);
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SecurityEvidenceFollowsVisiblePriorityOrder() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid deviceId = Guid.CreateVersion7();
        using WebApplicationFactory<Program> factory = CreateSnapshotFactory(identity.Address, new SnapshotClient(), deviceId);
        using HttpClient client = PingTestSite.Client(factory);
        await PingTestSite.LoginAsync(client, "reader", token);

        async Task<AngleSharp.Dom.IDocument> Open(string url)
        {
            using HttpResponseMessage response = await client.GetAsync(url, token);
            response.EnsureSuccessStatusCode();
            return await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        }

        AngleSharp.Dom.IDocument list = await Open("/security?search=security");
        AngleSharp.Dom.IElement first = list.QuerySelector("tbody tr")!;
        Assert.Contains("TEST-123", first.TextContent);
        string link = first.QuerySelector("a.button")!.GetAttribute("href")!;
        Assert.Contains("selection=1", link);
        AngleSharp.Dom.IDocument details = await Open(link);
        Assert.Contains("security finding", details.QuerySelector("dialog")!.TextContent);
        string finding = details.QuerySelector("dialog a[href*='/vulnerabilities?']")!.GetAttribute("href")!;
        AngleSharp.Dom.IDocument findings = await Open(finding);
        Assert.AreEqual(link, findings.QuerySelector("[data-dialog-close]")!.GetAttribute("href"));
        Assert.AreEqual(link, findings.QuerySelector("input[name=timeline]")!.GetAttribute("value"));
        string next = details.QuerySelector(".event-navigation a")!.GetAttribute("href")!;
        Assert.Contains("search=security", next);
        Assert.Contains("selection=0", next);
        Assert.Contains("security rule", (await Open(next)).QuerySelector("dialog")!.TextContent);

        string record = $"/devices/{deviceId:D}/host-logs/{Guid.CreateVersion7():D}/{Guid.CreateVersion7():D}";
        const string timeline = "/events?source=host-log&page=2&selection=1#event-controls";
        Assert.AreEqual(timeline, (await Open($"{record}?timeline={Uri.EscapeDataString(timeline)}")).QuerySelector("[data-dialog-close]")!.GetAttribute("href"));
        Assert.AreEqual($"/devices/{deviceId:D}?tab=logs", (await Open($"{record}?timeline=//example.org")).QuerySelector("[data-dialog-close]")!.GetAttribute("href"));
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task FedoraArchiveShowsPackageEvidence() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid deviceId = Guid.CreateVersion7();
        using WebApplicationFactory<Program> site = CreateSnapshotFactory(identity.Address, new SnapshotClient(), deviceId);
        using WebApplicationFactory<Program> factory = site.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IVulnerabilityClient, FedoraFindings>()));
        factory.UseKestrel(0);
        factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IPage page = await browser.NewPageAsync();
        string destination = $"/devices/{deviceId:D}/vulnerabilities?search=CVE-2025-7039";
        await page.RouteAsync($"**/api/v1/devices/{deviceId:D}/vulnerabilities/*/advisory",
            route => route.FulfillAsync(new() { Json = new { advisoryId = "FEDORA-2025-16acfe9927" } }));
        await page.GotoAsync(new Uri(factory.ClientOptions.BaseAddress, $"/account/login?ReturnUrl={Uri.EscapeDataString(destination)}").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator findings = page.Locator("dialog[data-workspace-dialog]");
        await Assertions.Expect(findings).ToContainTextAsync("此版本已封存");
        await Assertions.Expect(findings).ToContainTextAsync("已修補 1");
        await Assertions.Expect(findings).ToContainTextAsync("無已知安全公告 1");
        await Assertions.Expect(findings).ToContainTextAsync("無法判定 1");
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("FEDORA-2025-16acfe9927");
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } folder)
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, "fedora.png"), Animations = ScreenshotAnimations.Disabled });
        await findings.Locator("[data-detail-open]").First.ClickAsync();
        ILocator detail = findings.Locator("dialog[open]");
        await Assertions.Expect(detail).ToContainTextAsync("CVE-2025-7039");
        await Assertions.Expect(detail).ToContainTextAsync("未逐一驗證 CVE");
        await Assertions.Expect(detail.Locator("[data-empty]")).ToBeVisibleAsync();
        await Assertions.Expect(detail.Locator(".advisory-links a")).ToHaveAttributeAsync("href", "https://bodhi.fedoraproject.org/updates/FEDORA-2025-16acfe9927");
        await detail.Locator("[data-detail-close]").First.ClickAsync();
        await findings.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(findings.Locator("tbody tr").First).ToContainTextAsync("glib2-devel.x86_64");
        await page.SetViewportSizeAsync(390, 844);
        await Assertions.Expect(findings.Locator("td[data-label='套件']", new() { HasText = "glib2-devel.x86_64" })).ToBeVisibleAsync();
        Assert.IsTrue(await findings.EvaluateAsync<bool>("dialog => dialog.scrollWidth <= dialog.clientWidth + 1"));
    }, TestContext.CancellationToken);

    private sealed class FedoraFindings : IVulnerabilityClient
    {
        public Task<CurrentVulnerabilityPage?> GetCurrentAsync(Guid deviceId, int page, string? search, int? state, CancellationToken token, int gapPage = 1, string? rankingVersion = null)
        {
            string version = new('b', 64);
            Assert.AreEqual("CVE-2025-7039", search);
            Assert.IsTrue(page == 1 || rankingVersion == version);
            return Task.FromResult<CurrentVulnerabilityPage?>(new(VulnerabilityCoverageStatus.Current, 3, 1,
                [new(Guid.CreateVersion7(), page == 1 ? "glib2.x86_64" : "glib2-devel.x86_64", "FEDORA-2025-16acfe9927", page == 1 ? 0 : 1,
                    1, 0, DateTimeOffset.UtcNow, page == 1 ? "0:2.84.3-1.fc42" : "0:2.84.4-1.fc42", FixedVersion: "0:2.84.4-1.fc42",
                    Fedora: new("Low", ["CVE-2025-7039"]))], page, page == 1, RankingVersion: version,
                SourceProvider: "fedora-42-x86_64", Fedora: new(true, 1, 1, 0, 1)));
        }

        public Task<VulnerabilityHistoryPage?> GetHistoryAsync(Guid deviceId, Guid findingId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private static WebApplicationFactory<Program> CreateSnapshotFactory(string identityAddress, SnapshotClient client, Guid deviceId, SnapshotMachines? machines = null, IEsxiMonitoring? esxi = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identityAddress);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Security:Url", "http://security");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IVulnerabilityClient, SnapshotFindings>();
                services.RemoveAll<IHostMonitoringClient>(); services.AddSingleton<IHostMonitoringClient>(client);
                services.RemoveAll<IHostPerformanceReader>(); services.AddSingleton<IHostPerformanceReader>(client);
                services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(new SnapshotStatus());
                services.RemoveAll<IAgentStatusReader>(); services.AddSingleton<IAgentStatusReader>(new SnapshotStatus(machines is not null));
                if (esxi is not null) services.AddSingleton(esxi);
                if (machines is not null) services.AddSingleton<IVirtualMachineReader>(machines);
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new SnapshotDevice(deviceId, esxi is not null));
                services.AddHttpClient<HostLogEvidenceReader>().ConfigurePrimaryHttpMessageHandler(() => new SnapshotEvidence());
                services.AddHttpClient<RemoteTimelineReader>().ConfigurePrimaryHttpMessageHandler(() => new SnapshotEvents(deviceId));
                services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new SnapshotSecurity(client));
            });
        });

    private sealed class SnapshotEvents(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new EventTimelinePage([
                    new("sigma", DateTimeOffset.UtcNow, id, "device", "Sigma", "security rule", $"/devices/{id:D}"),
                    new("vulnerability", DateTimeOffset.UtcNow, id, "device", "TEST-123", "security finding", $"/devices/{id:D}/vulnerabilities?search=TEST-123")
                ], 1, false, false)) });
    }

    private sealed class SnapshotEvidence : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostLogEvidenceView(
                    "system", 1, DateTimeOffset.UtcNow, "<Event />", "agent.exe", [new("Image", "agent.exe")])) });
    }

    private sealed class SnapshotDevice(Guid id, bool esxi) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "snapshot server", "127.0.0.5", [], !esxi, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))
            {
                IsEsxi = esxi,
                Adapters = [new("virtual", "Bridge", null, ["192.0.2.1"]), new("wired", "Ethernet", "02:00:00:00:00:01", ["127.0.0.5", "192.0.2.5", "2001:db8::5"]),
                            new("wifi & 2", "Wi-Fi", null, ["192.0.2.6"])]
            }) });
    }
    private static async Task VerifyRuntimeAsync(IPage page, ILocator host, SnapshotClient data, Uri baseAddress, string? capture)
    {
        await host.GetByRole(AriaRole.Link, new() { Name = "程序與連線", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("snapshot.exe", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(host.GetByText("部分資料未取得", new() { Exact = false })).ToBeVisibleAsync();
        ILocator runtime = host.Locator(".runtime-panel");
        ILocator cpu = runtime.Locator("th").Filter(new() { HasText = "CPU" });
        await cpu.Locator("a").ClickAsync();
        await Assertions.Expect(cpu).ToHaveAttributeAsync("aria-sort", "ascending");
        await cpu.Locator("a").ClickAsync();
        await Assertions.Expect(cpu).ToHaveAttributeAsync("aria-sort", "descending");
        Assert.Contains("sort=-cpu", page.Url);
        await Assertions.Expect(runtime.Locator(".runtime-row").First).ToContainTextAsync("0.0 %");
        await Assertions.Expect(runtime.Locator(".runtime-row").Last).ToContainTextAsync("—");
        await runtime.Locator("summary").First.PressAsync("Enter");
        ILocator details = runtime.Locator(".runtime-detail").First;
        await Assertions.Expect(details).ToBeVisibleAsync();
        await Assertions.Expect(details).ToContainTextAsync("services.exe PID 1");
        await Assertions.Expect(details).ToContainTextAsync("TCP 127.0.0.1:9000");
        await Assertions.Expect(details).ToContainTextAsync("0 B/s / 2.0 KiB/s");
        await CaptureRuntime("processes");
        await RefreshRuntime();
        await Assertions.Expect(details).ToBeVisibleAsync();
        await details.GetByRole(AriaRole.Button, new() { Name = "複製路徑" }).ClickAsync();
        await Assertions.Expect(details.Locator("[data-copy-feedback]")).ToHaveTextAsync("已複製");
        data.ReusedPid = true;
        await RefreshRuntime();
        await Assertions.Expect(details).ToBeHiddenAsync();
        data.ReusedPid = false;
        data.LegacyOrdering = true;
        await page.ReloadAsync();
        await Assertions.Expect(runtime.GetByRole(AriaRole.Status).Filter(new() { HasText = "未套用排序" })).ToBeVisibleAsync();
        await Assertions.Expect(runtime.Locator("th[aria-sort], th a")).ToHaveCountAsync(0);
        data.LegacyOrdering = false;
        await host.GetByRole(AriaRole.Link, new() { Name = "OS 服務", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("snapshot-service", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(host.GetByText("snapshot.exe", new() { Exact = true })).ToHaveCountAsync(0);
        ILocator filters = host.Locator(".runtime-filters");
        await filters.Locator("[name=state]").SelectOptionAsync("running");
        await filters.Locator("[name=search]").FillAsync("service");
        await filters.GetByRole(AriaRole.Button).ClickAsync();
        await runtime.Locator("th a").Last.ClickAsync();
        await Assertions.Expect(runtime.Locator("th").Last).ToHaveAttributeAsync("aria-sort", "ascending");
        await host.GetByRole(AriaRole.Link, new() { Name = "下一頁", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("second-service", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(filters.Locator("[name=state]")).ToHaveValueAsync("running");
        Assert.Contains("listPage=2", page.Url);
        Assert.Contains("sort=startup", page.Url);
        Assert.Contains("search=service", page.Url);
        await host.GetByRole(AriaRole.Link, new() { Name = "監聽埠", Exact = true }).ClickAsync();
        await Assertions.Expect(host.GetByText("127.0.0.1", new() { Exact = true })).ToBeVisibleAsync();
        await runtime.Locator("th a").First.ClickAsync();
        await Assertions.Expect(runtime.Locator("th").First).ToHaveAttributeAsync("aria-sort", "ascending");
        await Assertions.Expect(runtime.Locator(".runtime-row").First).ToContainTextAsync("svc-monitor");
        await Assertions.Expect(runtime.Locator(".runtime-row").Last).ToContainTextAsync("未能確認");
        await Assertions.Expect(runtime.Locator(".runtime-row").Last.Locator("details")).ToHaveCountAsync(0);
        await runtime.GetByText("9000", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(details.Locator("code")).ToHaveTextAsync(SnapshotSecurity.Path);
        await CaptureRuntime("listeners");
        string returnPath = Uri.EscapeDataString(new Uri(page.Url).PathAndQuery);
        foreach ((string culture, string title) in new[] { ("en", "Listening ports"), ("zh-Hans", "监听端口"), ("zh-TW", "監聽埠") })
        {
            await page.GotoAsync(new Uri(baseAddress, $"/culture/set?culture={culture}&returnUrl={returnPath}").ToString());
            await Assertions.Expect(runtime.GetByRole(AriaRole.Table, new() { Name = title })).ToBeVisibleAsync();
            await runtime.Locator("summary").First.ClickAsync();
            await CaptureRuntime($"listeners-{culture}");
        }
        await Assertions.Expect(host.GetByText("snapshot.exe", new() { Exact = true })).ToBeVisibleAsync();
        await filters.Locator("[name=protocol]").SelectOptionAsync("tcp");
        await filters.Locator("[name=port]").FillAsync("443");
        await filters.GetByRole(AriaRole.Button).ClickAsync();
        await Assertions.Expect(host.GetByText("沒有符合條件的項目")).ToBeVisibleAsync();
        await filters.GetByRole(AriaRole.Link).ClickAsync();
        await Assertions.Expect(host.GetByText("127.0.0.1", new() { Exact = true })).ToBeVisibleAsync();
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await filters.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth"));

        async Task CaptureRuntime(string name)
        {
            foreach (int width in new[] { 1280, 390 })
            {
                await page.SetViewportSizeAsync(width, 844);
                Assert.IsTrue(await runtime.EvaluateAsync<bool>("e => e.scrollWidth <= e.clientWidth && document.documentElement.scrollWidth <= innerWidth"));
                if (capture is not null) await runtime.ScreenshotAsync(new() { Path = Path.Combine(capture, $"{name}-{width}.png") });
            }
            await page.SetViewportSizeAsync(1280, 844);
        }

        async Task RefreshRuntime()
        {
            await page.RunAndWaitForResponseAsync(() => page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))"),
                response => response.Url.Contains("_live=1", StringComparison.Ordinal), new() { Timeout = 20000 });
            await page.WaitForFunctionAsync("!document.documentElement.hasAttribute('data-live-refresh')");
        }
    }

    private sealed class SnapshotSecurity(SnapshotClient client) : HttpMessageHandler
    {
        public const string Path = @"C:\Program Files\Snapshot Monitor\Application\snapshot.exe";
        private readonly DateTimeOffset started = DateTimeOffset.UtcNow.AddHours(-2);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            if (!uri.AbsolutePath.EndsWith("/inventory/runtime", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(uri.Query);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RuntimeRow process = new("snapshot.exe", 42, client.ReusedPid ? started.AddMinutes(1) : started,
                ParentProcessId: 1, ParentName: "services.exe", AccountName: "svc-monitor", ExecutablePath: Path);
            RuntimeRow[] rows = query["source"].ToString() switch
            {
                "HostProcesses" => [process with { Usage = new(now, 128 << 20, 0, 0, 2048), Listeners = [new("tcp", "127.0.0.1", 9000)] },
                    new("services.exe", 1, started.AddMinutes(-1))],
                "HostServices" => [new(query["page"] == "2" ? "second-service" : "snapshot-service", State: "Running")],
                "HostListeners" when query.ContainsKey("port") && query["port"] != "9000" => [],
                "HostListeners" => [process with { Protocol = "tcp", Address = "127.0.0.1", Port = 9000 },
                    new("", 51, Protocol: "udp", Address: "::", Port: 9200)],
                _ => throw new InvalidOperationException()
            };
            RuntimePage result = new(rows, query["source"] == "HostServices" ? 21 : rows.Length, now)
            {
                AppliedSort = client.LegacyOrdering ? null : query.GetValueOrDefault("sort").FirstOrDefault(),
                IsPartial = query["source"] == "HostProcesses", ProcessesObservedAt = now, ProcessesPartial = true,
                ListenersObservedAt = now, ListenersPartial = false
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
    [TestMethod]
    public Task VirtualMachinesStayOnTheHost() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid deviceId = Guid.CreateVersion7(); SnapshotClient data = new();
        SnapshotMachines machines = new();
        using WebApplicationFactory<Program> factory = CreateSnapshotFactory(identity.Address, data, deviceId, machines);
        bool visual = Environment.GetEnvironmentVariable("VIGILOOM_VISUAL_QA") == "1";
        factory.UseKestrel(visual ? 5043 : 0); factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        string destination = $"/devices/{deviceId:D}?tab=vms";
        await page.GotoAsync(new Uri(factory.ClientOptions.BaseAddress, $"/account/login?ReturnUrl={Uri.EscapeDataString(destination)}").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator panel = page.Locator(".vm-fleet");
        await Assertions.Expect(panel).ToContainTextAsync("build-01");
        Assert.AreEqual(deviceId, machines.LastDevice);
        await Assertions.Expect(panel.Locator("button, a, canvas")).ToHaveCountAsync(0);
        await Assertions.Expect(panel.GetByText("已關機")).ToBeVisibleAsync();
        await panel.Locator("summary").First.ClickAsync();
        await Assertions.Expect(panel.Locator("code").First).ToBeVisibleAsync();
        await panel.Locator("summary").First.ClickAsync();
        if (visual) await page.ScreenshotAsync(new() { Path = Path.Combine(Path.GetTempPath(), "vm-desktop.png"), FullPage = true });
        await page.SetViewportSizeAsync(390, 844);
        await Assertions.Expect(panel.GetByText("build-01", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("thead")).ToBeHiddenAsync();
        Assert.IsTrue(await panel.Locator(".table").EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth + 1"));
        if (visual) await page.ScreenshotAsync(new() { Path = Path.Combine(Path.GetTempPath(), "vm-mobile.png"), FullPage = true });
        machines.Status = VmCollection.PermissionDenied;
        await page.ReloadAsync();
        await Assertions.Expect(panel).ToContainTextAsync("沒有讀取");
        machines.Status = VmCollection.Failed;
        await page.ReloadAsync();
        await Assertions.Expect(panel).ToContainTextAsync("採集失敗");
        machines.Status = VmCollection.Complete;
        machines.Empty = true;
        await page.ReloadAsync();
        await Assertions.Expect(panel).ToContainTextAsync("沒有虛擬機器");
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task EsxiUsesHostWorkspaceWithoutAgentControls() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid id = Guid.CreateVersion7();
        SnapshotEsxi source = new();
        using WebApplicationFactory<Program> factory = CreateSnapshotFactory(identity.Address, new SnapshotClient(), id, esxi: source);
        bool visual = Environment.GetEnvironmentVariable("VIGILOOM_VISUAL_QA") == "1";
        factory.UseKestrel(visual ? 5043 : 0);
        factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IPage page = await browser.NewPageAsync();
        string path = $"/devices/{id:D}";
        Uri host = new(factory.ClientOptions.BaseAddress, path);
        await page.GotoAsync(host.ToString());
        await Assertions.Expect(page.Locator(".host-workspace")).Not.ToContainTextAsync("ESXi API");
        await page.GotoAsync(new Uri(host, $"/account/login?ReturnUrl={Uri.EscapeDataString(path)}").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator panel = page.Locator(".host-workspace");
        await Assertions.Expect(panel).ToContainTextAsync("ESXi API · 已連線");
        await Assertions.Expect(panel.Locator(".tabs [aria-disabled=true]")).ToHaveCountAsync(2);
        await Assertions.Expect(panel).ToContainTextAsync("fast-nfs · 遠端");
        await Assertions.Expect(panel).ToContainTextAsync("vmnic0");
        await Assertions.Expect(panel).Not.ToContainTextAsync("心跳");
        await Capture("performance");
        foreach (string suffix in new[] { "?tab=agent", "?tab=security", "/vulnerabilities", "/yara-scans" })
        {
            await page.GotoAsync(host + suffix);
            await Assertions.Expect(panel.Locator(".host-performance")).ToBeVisibleAsync();
        }
        await page.GotoAsync(host + "?tab=inventory");
        await Assertions.Expect(panel).ToContainTextAsync("VMkernel");
        await Assertions.Expect(panel).ToContainTextAsync("192.0.2.5");
        await page.GotoAsync(host + "?tab=processes");
        await Assertions.Expect(panel).ToContainTextAsync("NTP daemon");
        await Capture("services");
        ILocator services = panel.Locator(".runtime-panel");
        await services.Locator("th a").Last.ClickAsync();
        await Assertions.Expect(services.Locator(".runtime-row").First).ToContainTextAsync("TSM-SSH");
        await services.Locator("input[name=search]").FillAsync("NTPD");
        await services.GetByRole(AriaRole.Button).ClickAsync();
        await Assertions.Expect(services.Locator(".runtime-row")).ToHaveCountAsync(1);
        await Assertions.Expect(services.Locator(".runtime-row")).ToContainTextAsync("NTP daemon");
        await Assertions.Expect(services.Locator("th").Last).ToHaveAttributeAsync("aria-sort", "ascending");
        await page.GotoAsync(host + "?tab=logs");
        await panel.Locator(".esxi-details summary").ClickAsync();
        await Assertions.Expect(panel).ToContainTextAsync("sample diagnostic");
        await page.GotoAsync(host + "?tab=vms");
        await Assertions.Expect(panel).ToContainTextAsync("build-01");
        await Capture("vms");
        source.Failed = true;
        await page.ReloadAsync();
        await Assertions.Expect(panel).ToContainTextAsync("資料已過期");
        await Assertions.Expect(panel).ToContainTextAsync("連線逾時");
        await Assertions.Expect(panel).ToContainTextAsync("build-01");

        async Task Capture(string name)
        {
            foreach (int width in new[] { 1440, 390 })
            {
                await page.SetViewportSizeAsync(width, 900);
                if (visual)
                {
                    if (name == "performance") await page.Locator(".host-performance canvas, .host-performance svg").First.WaitForAsync();
                    await page.ScreenshotAsync(new() { Path = Path.Combine(Path.GetTempPath(), $"esxi-{name}-{width}.png"), FullPage = true });
                }
                await page.WaitForFunctionAsync("document.documentElement.scrollWidth <= innerWidth", null, new() { Timeout = 5000 });
            }
            await page.SetViewportSizeAsync(1440, 900);
        }
    }, TestContext.CancellationToken);

    private sealed class SnapshotEsxi : IEsxiMonitoring
    {
        private readonly Guid guest = Guid.CreateVersion7();
        public bool Failed { get; set; }
        public Task<EsxiStatus> TestAsync(string address, EsxiLogin login, CancellationToken token) => Task.FromResult(EsxiStatus.Connected);
        public Task<EsxiOverview?> ReadAsync(Guid deviceId, bool includeMachines, bool includeLogs, CancellationToken token, bool includeRuntime = false)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            EsxiInventory inventory = new("esx01", "VMware ESXi 8.0", "Test", "Server", "CPU", 16, 64L << 30, 8000,
                [new("vmnic0", "vmnic0", "02:00:00:00:01:01", [])], [new("vmk0", "vmk0", null, ["192.0.2.5"])],
                [new("fast-nfs", EsxiStorage.Remote, 1024L << 30, 500L << 30), new("local-ssd", EsxiStorage.Local, 256L << 30, 100L << 30)],
                [new("ntpd", "NTP daemon", true), new("TSM-SSH", "SSH", false)], false);
            return Task.FromResult<EsxiOverview?>(new(Failed ? EsxiStatus.Timeout : EsxiStatus.Connected, now, now,
                inventory, now, includeMachines ? [new(guest, "build-01", VmPower.Running, "Ubuntu", 800, 4, 24, 4L << 30)] : null,
                includeLogs ? new(EsxiStatus.Connected, [new("hostd", ["sample diagnostic"])]) : null));
        }

        public Task<EsxiSample[]> PerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token) =>
            Task.FromResult(Enumerable.Range(0, 30).Select(i => new EsxiSample(until.AddMinutes(i - 30), 20 + 5 * Math.Sin(i),
                22L << 30, [new("vmnic0", 120000 + i * 3500, 100000 - i * 1500)])).ToArray());
    }

    private sealed class SnapshotMachines : IVirtualMachineReader
    {
        private readonly Guid guest = Guid.CreateVersion7();
        public Guid LastDevice { get; private set; }
        public VmCollection Status { get; set; }
        public bool Empty { get; set; }
        public Task<VmOverview?> ReadAsync(Guid deviceId, CancellationToken token)
        {
            LastDevice = deviceId;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            VmBatch batch = new(VmBatch.Version, Guid.CreateVersion7(), now, Hypervisor.HyperV, Status,
                Status == VmCollection.Complete && !Empty
                    ? [new(guest, "build-01", VmPower.Running, "Ubuntu", 64030, 4, 24, 4294967296, 68719476736, 4200, 9000),
                       new(Guid.CreateVersion7(), "archive", VmPower.Off)] : []);
            return Task.FromResult<VmOverview?>(new(batch, false));
        }
    }

    private sealed class SnapshotStatus(bool virtualization = false) : IPingStatusReader, IAgentStatusReader
    {
        public Task<AgentConnectionStatus?> GetAsync(Guid id, CancellationToken token) => Task.FromResult<AgentConnectionStatus?>(new(id, AgentConnectionState.Online, DateTimeOffset.UtcNow, 90) { HasVirtualization = virtualization });
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) => Task.FromResult(new DevicePingStatus(id, []));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<Vigiloom.Contracts.Resources.PingDeviceSnapshot> devices, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DevicePingStatus>>(new Dictionary<Guid, DevicePingStatus>());
    }

    private sealed class SnapshotFindings : IVulnerabilityClient
    {
        public Task<CurrentVulnerabilityPage?> GetCurrentAsync(Guid deviceId, int page, string? search, int? state, CancellationToken token, int gapPage = 1, string? rankingVersion = null)
        {
            if (search == "WIN-")
            {
                string version = new('a', 64);
                Assert.IsTrue(page == 1 || rankingVersion == version);
                WindowsFindingDetails details = new([], true, page == 2, false, true, ["5143582"],
                    [new("5143582", "5066586", Guid.CreateVersion7(), DateTimeOffset.UtcNow)], MicrosoftSeverity: "Important");
                return Task.FromResult<CurrentVulnerabilityPage?>(new(VulnerabilityCoverageStatus.Current, 1, 0,
                    [new(Guid.CreateVersion7(), "Windows Server 2019", page == 1 ? "CVE-2025-1234" : $"WIN-{page}", page == 1 ? 1 : 3, 0, 3,
                        DateTimeOffset.UtcNow, null, KnownExploited: true, EpssProbability: 0.023m, WindowsDetails: details),
                     new(Guid.CreateVersion7(), "Windows Server 2019", "WIN-MANUAL", 3, 0, 3, DateTimeOffset.UtcNow, null,
                         WindowsDetails: new([], true, false, false, true))], page, page == 1,
                    Windows: new(DateTimeOffset.UtcNow, false, "Ready", [], 1, false, false),
                    RankingVersion: version, WindowsProductDiscoveryComplete: true, WindowsCatalogComplete: false));
            }
            return Task.FromResult<CurrentVulnerabilityPage?>(new(VulnerabilityCoverageStatus.Current, 1, 0,
                [new(Guid.CreateVersion7(), "example-package", "TEST-123", 0, 0, 0, DateTimeOffset.UtcNow, "1.0", FixedVersion: "1.1", UbuntuPriority: "High")], page, false));
        }

        public Task<VulnerabilityHistoryPage?> GetHistoryAsync(Guid deviceId, Guid findingId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private sealed class SnapshotClient : IHostMonitoringClient, IHostPerformanceReader
    {
        private readonly Guid message = Guid.CreateVersion7();
        private readonly Guid agent = Guid.CreateVersion7();
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        public (TimeSpan Range, int BucketSeconds) AggregateRequest { get; private set; }
        public (DateTimeOffset From, DateTimeOffset Until) LogRange { get; private set; }

        public Task<HostMetricPage?> GetMetricsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, AgentMetricKind? kind, CancellationToken token) =>
            Task.FromResult<HostMetricPage?>(new(kind == AgentMetricKind.CpuTotalPercent
                ? [new HostMetricValue(now, now, AgentMetricKind.CpuTotalPercent, "cpu-a", null, 15) { AgentId = agent }] : [], null));
        public bool ReusedPid { get; set; }
        public bool LegacyOrdering { get; set; }
        public bool MetricsUnavailable { get; set; }
        public bool ReceiveUnavailable { get; set; }
        public Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token) =>
            Task.FromResult<HostMetricValue[]?>(MetricsUnavailable ? null :
            [
                new(now, now, AgentMetricKind.CpuTotalPercent, "cpu-a", null, 15) { AgentId = agent },
                new(now, now, AgentMetricKind.NetworkReceivedBytesPerSecond, "system.network", "virtual", 0) { AgentId = agent },
                new(now, now, AgentMetricKind.NetworkReceivedBytesPerSecond, "system.network", "wired", 1_000_000) { AgentId = agent },
                new(now, now, AgentMetricKind.NetworkSentBytesPerSecond, "system.network", "wired", 250_000) { AgentId = agent },
                new(now, now, AgentMetricKind.NetworkReceivedErrorsPerSecond, "system.network", "wired", 0) { AgentId = agent },
                new(now, now, AgentMetricKind.NetworkReceivedBytesPerSecond, "system.network", "wifi & 2", 2_000) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeTotalBytes, "volume", "/data", 100L << 30) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeAvailableBytes, "volume", "/data", 40L << 30) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeTotalBytes, "volume", "/", 100L << 30) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeAvailableBytes, "volume", "/", 80L << 30) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeTotalBytes, "volume", "/boot", 96L << 20) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeAvailableBytes, "volume", "/boot", 0) { AgentId = agent },
                new(now, now, AgentMetricKind.VolumeTotalBytes, "volume", "/mnt/long-volume-name-without-a-matching-sample", 100L << 30) { AgentId = agent },
                new(now.AddMinutes(-1), now, AgentMetricKind.VolumeAvailableBytes, "volume", "/mnt/long-volume-name-without-a-matching-sample", 0) { AgentId = agent },
                new(now.AddMinutes(-1), now, AgentMetricKind.VolumeTotalBytes, "volume", "/removed", 100) { AgentId = agent },
                new(now.AddMinutes(-1), now, AgentMetricKind.VolumeAvailableBytes, "volume", "/removed", 0) { AgentId = agent }
            ]);
        public Task LogGate { get; set; } = Task.CompletedTask;
        public string LatestLog { get; set; } = "latest log";
        public async Task<HostLogPage?> GetLogsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token, HostLogFilter? filter = null)
        {
            await LogGate.WaitAsync(token);
            LogRange = (from, until);
            string text = filter?.Page == 3 ? "oldest log" : cursor is null ? LatestLog : "older log";
            return filter is { EventId: 1, Process: "agent.exe" }
                ? new([new(agent, message, Guid.CreateVersion7(), AgentLogSourceKind.WindowsEvent, "System", 1, now, now, "",
                    "Sysmon", 1, "4", null, null, null, Summary: "agent.exe")], null)
                : new([new(agent, Guid.CreateVersion7(), Guid.CreateVersion7(), AgentLogSourceKind.TextFile,
                "log", 1, now, now, text, null, null, null, null, null, null)], filter?.Page == 3 ? null : "next",
                Facets: new([new(AgentLogSourceKind.WindowsEvent, "System", null, null, 7)], [new("Information", 51)], []));
        }
        public Task<HostMetricThresholdStatus?> GetMetricThresholdAsync(Guid deviceId, Guid agentId, AgentMetricKind kind, string source, string? dimension, CancellationToken token) =>
            Task.FromResult<HostMetricThresholdStatus?>(null);

        public Task<DeviceInventoryView?> GetInventoryAsync(Guid deviceId, CancellationToken token)
        {
            InventorySource[] sources = [InventorySource.HostProcesses, InventorySource.HostServices, InventorySource.HostListeners];
            return Task.FromResult<DeviceInventoryView?>(new(deviceId, agent, sources.Select(source =>
                new InventorySourceView(source, now, null, null, null, now, message, now, 1, 1)).ToArray()));
        }
        public Task<InventoryChangePage?> GetInventoryChangesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, InventorySource? source, string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<InventorySnapshotChunkView?> GetInventoryChunkAsync(Guid deviceId, InventorySource source, Guid snapshotId, int chunkIndex, CancellationToken token) => throw new NotSupportedException();
        public Task<HostMetricSeriesPage?> GetMetricSeriesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, int page, CancellationToken token) => throw new NotSupportedException();
        public Task<HostMetricAggregate?> AggregateMetricsAsync(Guid deviceId, Guid agentId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, string source, string? dimension, int bucketSeconds, CancellationToken token)
        {
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(from.ToUnixTimeSeconds() / bucketSeconds * bucketSeconds);
            if (source == "system.network")
            {
                bool receive = kind == AgentMetricKind.NetworkReceivedBytesPerSecond;
                if (ReceiveUnavailable && receive) throw new HttpRequestException("Receive metrics unavailable");
                HostMetricBucket[] buckets = (dimension, receive) switch
                {
                    ("wired", true) => [new(start, from, 0, 1_250_000, 500_000, 3),
                        new(start.AddSeconds(bucketSeconds), from.AddSeconds(bucketSeconds), 1_000_000, 1_000_000, 1_000_000, 1)],
                    ("wired", false) => [new(start, from, 0, 250_000, 125_000, 2)],
                    ("wifi & 2", true) => [new(start, from, 2_000, 2_000, 2_000, 1)],
                    _ => []
                };
                return Task.FromResult<HostMetricAggregate?>(new(agentId, source, dimension, bucketSeconds, buckets));
            }
            AggregateRequest = (until - from, bucketSeconds);
            return Task.FromResult<HostMetricAggregate?>(new(agentId, source, dimension, bucketSeconds,
                [new HostMetricBucket(start, from, 15, 15, 15, 1)]));
        }
        public Task<SigmaDetectionEventPage?> GetDetectionsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<SigmaDetectionGapPage?> GetDetectionGapsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) => throw new NotSupportedException();
        public Task<IocDetectionPage?> GetIocDetectionsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, int page, CancellationToken token) => throw new NotSupportedException();
        public Task<DeviceIntegrityView?> GetIntegrityAsync(Guid deviceId, CancellationToken token) => throw new NotSupportedException();
        public Task<IntegritySnapshotChunkView?> GetIntegrityChunkAsync(Guid deviceId, Guid scopeId, Guid snapshotId, int chunkIndex, CancellationToken token) => throw new NotSupportedException();
        public Task<IntegrityChangePage?> GetIntegrityChangesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) => throw new NotSupportedException();
    }
}
