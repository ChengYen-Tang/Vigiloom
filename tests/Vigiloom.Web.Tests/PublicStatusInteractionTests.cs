using Vigiloom.Infrastructure.Clients.Network;
using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Contracts.Network;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Browser")]
public sealed class PublicStatusInteractionTests(TestContext context)
{
    [TestMethod]
    public async Task AnonymousCanExplorePublishedStatusInBothRuntimes()
    {
        CancellationToken token = context.CancellationToken;
        Status status = new();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Identity:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPublicStatusClient>();
                services.AddSingleton<IPublicStatusClient>(status);
                services.AddHttpClient<RemotePingHistory>().ConfigurePrimaryHttpMessageHandler(() => new PublishedHistory());
            });
        });
        web.UseKestrel(0);
        web.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        string devicePath = $"/api/v1/public/devices/{status.DeviceId:D}";
        await page.RouteAsync($"**{devicePath}", async route =>
        {
            PublicDevice? device = await status.DeviceAsync(status.DeviceId, token);
            if (device is null) await route.FulfillAsync(new() { Status = 404 });
            else await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(device) });
        });
        bool checkRevocation = false;
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource revoke = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync($"**{devicePath}/events", async route =>
        {
            if (!checkRevocation)
            {
                await route.FulfillAsync(new() { ContentType = "text/event-stream", Body = ": ok\n\n" });
                return;
            }
            connected.TrySetResult();
            await revoke.Task.WaitAsync(token);
            await route.FulfillAsync(new() { ContentType = "text/event-stream", Body = "event: unavailable\ndata: {}\n\n" });
        });

        Uri address = web.ClientOptions.BaseAddress;
        await using AutoRenderGate gate = await AutoRenderGate.HoldAsync(page);
        try
        {
            await page.GotoAsync(address.ToString());
            await Assertions.Expect(page.Locator(".stat").Filter(new() { HasText = "設備可達" })).ToContainTextAsync("1 / 1");
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "平台管理", Exact = true })).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("header .language-choice")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("header .group-filter, header .history-filter")).ToHaveCountAsync(0);
            await page.Locator("main .group-filter > summary").ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "External group" }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, $"/?group={status.GroupId:D}").ToString());
            await Assertions.Expect(page.Locator(".group-filter > summary")).ToHaveTextAsync("External group");
            await Assertions.Expect(page.Locator(".split .overview-trend")).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "群組監控對象" })).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Link, new() { Name = "群組趨勢" }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, $"/workspace/trends?group={status.GroupId:D}").ToString());
            await Assertions.Expect(page.Locator(".trend-summary")).ToBeVisibleAsync();
            Assert.AreEqual(TimeSpan.FromHours(24), status.RequestedRange);
            await page.Locator(".history-filter > summary").ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "過去 1 小時" }).ClickAsync();
            await Assertions.Expect(page.Locator(".history-filter > summary")).ToHaveTextAsync("過去 1 小時");
            await Assertions.Expect(page.Locator(".group-filter > summary")).ToHaveTextAsync("External group");
            Assert.AreEqual(TimeSpan.FromHours(1), status.RequestedRange);
            await page.GetByRole(AriaRole.Link, new() { Name = "回到總覽" }).ClickAsync();
            await Assertions.Expect(page.Locator(".group-filter > summary")).ToHaveTextAsync("External group");
            await Assertions.Expect(page.Locator(".history-filter > summary")).ToHaveTextAsync("過去 1 小時");
            await page.GetByRole(AriaRole.Link, new() { Name = "設備可達", Exact = true }).ClickAsync();
            ILocator dialog = page.GetByRole(AriaRole.Dialog);
            await Assertions.Expect(dialog).ToContainTextAsync("Public network");
            await dialog.GetByRole(AriaRole.Link, new() { Name = "查看完整清單" }).ClickAsync();
            await page.SetViewportSizeAsync(390, 844);
            ILocator filters = page.Locator(".distribution-key");
            await filters.GetByRole(AriaRole.Link, new() { Name = "離線" }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, $"/devices?group={status.GroupId:D}&status=Unreachable").ToString());
            await Assertions.Expect(page.GetByText("沒有符合條件的設備", new() { Exact = true })).ToBeVisibleAsync();
            await filters.GetByRole(AriaRole.Link, new() { Name = "全部" }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "Public network" })).ToBeVisibleAsync();
            await CheckMobileLayoutAsync("devices");
            ILocator view = page.GetByRole(AriaRole.Link, new() { Name = "查看", Exact = true });
            Assert.AreEqual(await page.GetByRole(AriaRole.Link, new() { Name = "Public network", Exact = true }).GetAttributeAsync("href"),
                await view.GetAttributeAsync("href"));
            await view.ClickAsync();
            await Assertions.Expect(page.Locator(".tabs [aria-current=page]")).ToHaveTextAsync("設備詳情");
            await Assertions.Expect(page.Locator("main.host-workspace h1")).ToHaveTextAsync("Public network");
            await Assertions.Expect(page.Locator("main.host-workspace")).ToContainTextAsync("12 ms");
            await Assertions.Expect(page.Locator("main.host-workspace")).Not.ToContainTextAsync("主要目標");
            await Assertions.Expect(page.Locator("main.host-workspace")).Not.ToContainTextAsync("編輯設備");
            await page.GetByRole(AriaRole.Link, new() { Name = "Ping 歷史" }).ClickAsync();
            await Assertions.Expect(page.Locator("main.host-workspace .time-series-chart")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("input[name=from]")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("select[name=target], dialog[open], main.host-workspace th:text-is('IP')")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("main.host-workspace tbody")).ToContainTextAsync("成功");
            await page.GetByRole(AriaRole.Link, new() { Name = "下一頁", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("main.host-workspace tbody")).ToContainTextAsync("逾時");
            await page.GotoAsync(new Uri(address, $"/services?group={status.GroupId:D}").ToString());
            await filters.GetByRole(AriaRole.Link, new() { Name = "異常或警告 2" }).ClickAsync();
            await Assertions.Expect(page.Locator(".directory-table tbody tr")).ToHaveCountAsync(2);
            await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "Public service" })).ToHaveCountAsync(0);
            await Assertions.Expect(filters.Locator("[aria-current=true]")).ToContainTextAsync("異常或警告");
            await Assertions.Expect(page.GetByText("Delayed service", new() { Exact = true })).ToHaveCountAsync(1);
            await filters.GetByRole(AriaRole.Link, new() { Name = "正常 1" }).ClickAsync();
            await Assertions.Expect(page.GetByText("Delayed service", new() { Exact = true })).ToHaveCountAsync(0);
            await filters.GetByRole(AriaRole.Link, new() { Name = "異常或警告 2" }).ClickAsync();
            await CheckMobileLayoutAsync("services");
            await page.SetViewportSizeAsync(1280, 720);
            checkRevocation = true;
            await page.GotoAsync(new Uri(address, $"/status/devices/{status.DeviceId:D}").ToString());
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, $"/devices/{status.DeviceId:D}").ToString());
            await Assertions.Expect(page.Locator("main.host-workspace [data-runtime='Server']")).ToHaveCountAsync(1, new() { Timeout = 30_000 });
            await AssertRevocationAsync();

            status.ShowDevice = true;
            connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            revoke = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await page.ReloadAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "查看", Exact = true }).ClickAsync();
            await gate.ReleaseAsync();
            await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
            await page.ReloadAsync();
            await Assertions.Expect(page.Locator("main.host-workspace [data-runtime='WebAssembly']")).ToHaveCountAsync(1, new() { Timeout = 30_000 });
            await AssertRevocationAsync();
            await page.GotoAsync(new Uri(address, "/status/devices").ToString());
            await Assertions.Expect(page.GetByText("Public network", new() { Exact = true })).ToHaveCountAsync(0);
            await page.GotoAsync(new Uri(address, $"/devices/{status.DeviceId:D}?tab=agent&edit=true").ToString());
            await Assertions.Expect(page.Locator("main.host-workspace h1")).ToHaveTextAsync("找不到設備");
            await Assertions.Expect(page.Locator("main.host-workspace")).Not.ToContainTextAsync("Public network");
        }
        finally { revoke.TrySetResult(); }

        async Task CheckMobileLayoutAsync(string directory)
        {
            Assert.IsTrue(await page.Locator("main").EvaluateAsync<bool>("main => main.getBoundingClientRect().right <= 390 && main.scrollWidth <= main.clientWidth"));
            if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
                await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"{directory}-mobile.png") });
        }

        async Task AssertRevocationAsync()
        {
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            status.ShowDevice = false;
            revoke.TrySetResult();
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Public network" })).ToHaveCountAsync(0);
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, "/devices").ToString());
            await Assertions.Expect(page.GetByText("Public network", new() { Exact = true })).ToHaveCountAsync(0);
        }
    }

    private sealed class PublishedHistory : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/internal/v1/public-ping/history", request.RequestUri!.AbsolutePath);
            PingHistoryQuery? query = await request.Content!.ReadFromJsonAsync<PingHistoryQuery>(token);
            Assert.IsNotNull(query);
            DateTimeOffset at = query.From.AddHours(1);
            PingHistorySample sample = query.Page == 1
                ? new(at, at, PingOutcome.Success, true, 12, null)
                : new(query.From, query.From, PingOutcome.Timeout, false, null, null);
            PingHistoryBucket bucket = new(at, 1, 1, 0, 0, 0, 0, 0, 0, 12, 12, 12, false, at);
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new PingHistoryPage([], false, [sample], query.Page, 1, 2, [bucket], false, at))
            };
        }
    }

    private sealed class Status : IPublicStatusClient
    {
        public Guid GroupId { get; } = Guid.CreateVersion7();
        public Guid DeviceId { get; } = Guid.CreateVersion7();
        public TimeSpan RequestedRange { get; private set; }
        public bool ShowDevice { get; set; } = true;
        private PublicGroup Group => new(GroupId, "External group", ShowDevice ? 1 : 0, Services.Length);
        private PublicDevice Device => new(DeviceId, "Public network", "Operational", 12, DateTimeOffset.UtcNow, HasPublicHistory: true);
        private PublicService[] Services { get; } =
        [
            new(Guid.CreateVersion7(), "Public service", "Healthy"),
            new(Guid.CreateVersion7(), "Delayed service", "Degraded"),
            new(Guid.CreateVersion7(), "Failed service", "Unhealthy")
        ];
        public Task<PublicStatusSummary?> SummaryAsync(string? search, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult<PublicStatusSummary?>(PublicStatusSummary.From(ShowDevice ? [Device] : [], Services));
        public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicGroup>([Group], page, false));
        public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<PublicGroup?>(id == GroupId ? Group : null);
        public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicDevice>(ShowDevice ? [Device] : [], page, false));
        public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<PublicDevice?>(ShowDevice && id == DeviceId ? Device : null);
        public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicService>(Services, page, false));
        public Task<PublicService?> ServiceAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<PublicService?>(Services.FirstOrDefault(item => item.Id == id));
        public Task<PublicDeviceHistory?> DeviceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            RequestedRange = to - from;
            return Task.FromResult<PublicDeviceHistory?>(ShowDevice ? new([new(DateTimeOffset.UtcNow.AddMinutes(-5), 12)]) : null);
        }
        public Task<PublicServiceHistory?> ServiceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            DateTimeOffset yesterday = DateTime.UtcNow.Date.AddDays(-1);
            return Task.FromResult<PublicServiceHistory?>(new([new(yesterday, yesterday.AddDays(1), "Healthy", 1, 1)]));
        }
        public Task<PublicServiceHealthPeriods?> ServicePeriodsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
            Task.FromResult<PublicServiceHealthPeriods?>(new([], DateTimeOffset.UtcNow));
    }
}
