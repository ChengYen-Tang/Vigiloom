using System.Text.Json;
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
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPublicStatusClient>();
                services.AddSingleton<IPublicStatusClient>(status);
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
        await page.RouteAsync($"**{devicePath}/history?*", async route =>
        {
            PublicDeviceHistory? history = await status.DeviceHistoryAsync(status.DeviceId, default, default, token);
            if (history is null) await route.FulfillAsync(new() { Status = 404 });
            else await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(history) });
        });
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource revoke = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync($"**{devicePath}/events", async route =>
        {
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
            await page.GetByRole(AriaRole.Link, new() { Name = "群組趨勢" }).ClickAsync();
            await Assertions.Expect(page.Locator(".published-trends")).ToBeVisibleAsync();
            Assert.AreEqual(TimeSpan.FromHours(24), status.RequestedRange);
            await page.Locator(".history-filter > summary").ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "過去 1 小時" }).ClickAsync();
            await Assertions.Expect(page.Locator(".history-filter > summary")).ToHaveTextAsync("過去 1 小時");
            Assert.AreEqual(TimeSpan.FromHours(1), status.RequestedRange);
            await page.GetByRole(AriaRole.Link, new() { Name = "回到總覽" }).ClickAsync();
            await Assertions.Expect(page.Locator(".group-filter > summary")).ToHaveTextAsync("External group");
            await Assertions.Expect(page.Locator(".history-filter > summary")).ToHaveTextAsync("過去 1 小時");
            await page.GotoAsync(new Uri(address, $"/status/devices/{status.DeviceId:D}").ToString());
            await Assertions.Expect(page).ToHaveURLAsync(new Uri(address, $"/devices?history={status.DeviceId:D}").ToString());
            await Assertions.Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = "主要目標" })).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("[data-runtime='Server']").GetByRole(AriaRole.Heading, new() { Name = "Public network" })).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await AssertRevocationAsync();

            status.ShowDevice = true;
            connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            revoke = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await page.ReloadAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "查看歷史", Exact = true }).ClickAsync();
            await gate.ReleaseAsync();
            await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
            await page.ReloadAsync();
            await Assertions.Expect(page.Locator("[data-runtime='WebAssembly']").GetByRole(AriaRole.Heading, new() { Name = "Public network" })).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await AssertRevocationAsync();
            await page.GotoAsync(new Uri(address, "/status/devices").ToString());
            await Assertions.Expect(page.GetByText("Public network", new() { Exact = true })).ToHaveCountAsync(0);
        }
        finally { revoke.TrySetResult(); }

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

    private sealed class Status : IPublicStatusClient
    {
        public Guid GroupId { get; } = Guid.CreateVersion7();
        public Guid DeviceId { get; } = Guid.CreateVersion7();
        public Guid ServiceId { get; } = Guid.CreateVersion7();
        public TimeSpan RequestedRange { get; private set; }
        public bool ShowDevice { get; set; } = true;
        private PublicGroup Group => new(GroupId, "External group", ShowDevice ? 1 : 0, 1);
        private PublicDevice Device => new(DeviceId, "Public network", "Operational", 12, DateTimeOffset.UtcNow, HasPublicHistory: true);
        private PublicService Service => new(ServiceId, "Public service", "Healthy");
        public Task<PublicStatusSummary?> SummaryAsync(string? search, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult<PublicStatusSummary?>(PublicStatusSummary.From(ShowDevice ? [Device] : [], [Service]));
        public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicGroup>([Group], page, false));
        public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<PublicGroup?>(id == GroupId ? Group : null);
        public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicDevice>(ShowDevice ? [Device] : [], page, false));
        public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<PublicDevice?>(ShowDevice && id == DeviceId ? Device : null);
        public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) =>
            Task.FromResult(new PublicPage<PublicService>([Service], page, false));
        public Task<PublicService?> ServiceAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<PublicService?>(id == ServiceId ? Service : null);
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
