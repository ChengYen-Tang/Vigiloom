using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Network;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class PingHistoryInteractionTests(TestContext context)
{
    [TestMethod]
    public Task ReaderCanFilterPingHistoryAndRejectAnInvertedRange() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid id = Guid.CreateVersion7();
        History? history = new();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPingHistoryClient>();
                services.AddSingleton<IPingHistoryClient>(history);
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceResponse(id));
            });
        });
        web.UseKestrel(0); web.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync(new() { TimezoneId = "Asia/Taipei" });
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync(new Uri(web.ClientOptions.BaseAddress, $"/account/login?ReturnUrl=/devices/{id:D}/ping-history").ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator panel = page.Locator("main section").Filter(new() { Has = page.Locator("select[name=target]") });
        await panel.GetByRole(AriaRole.Cell, new() { Name = "12", Exact = true }).WaitForAsync();
        await Assertions.Expect(panel.GetByRole(AriaRole.Cell, new() { Name = "逾時", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(panel.GetByRole(AriaRole.Cell, new() { Name = "成功", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("figure.time-series-chart")).ToHaveCountAsync(1);
        await panel.Locator("input[name=from]").FillAsync("2027-01-01T01:00");
        await panel.Locator("input[name=to]").FillAsync("2027-01-01T03:00");
        await panel.Locator("select[name=target]").SelectOptionAsync("example.net");
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("target=example.net"));
        await Assertions.Expect(panel.GetByRole(AriaRole.Cell, new() { Name = "12", Exact = true })).ToBeVisibleAsync();
        Assert.AreEqual("example.net", history.LastQuery!.Target);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero), history.LastQuery.From);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 31, 19, 0, 0, TimeSpan.Zero), history.LastQuery.To);
        await Assertions.Expect(panel.GetByRole(AriaRole.Cell, new() { Name = "01/01 02:00", Exact = true })).ToBeVisibleAsync();
        await panel.Locator("select[name=target]").SelectOptionAsync("adapter:eth0");
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await Assertions.Expect(panel.Locator("select[name=target]")).ToHaveValueAsync("adapter:eth0");
        Assert.AreEqual("eth0", history.LastQuery!.AdapterId);
        Assert.IsNull(history.LastQuery.Target);
        history.Empty = true;
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await Assertions.Expect(panel.GetByText("此時段沒有 Ping 紀錄")).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("figure.time-series-chart")).ToHaveCountAsync(0);
        await panel.Locator("input[name=from]").FillAsync("2030-01-02T00:00");
        await panel.Locator("input[name=to]").FillAsync("2030-01-01T00:00");
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await Assertions.Expect(panel.GetByRole(AriaRole.Alert)).ToContainTextAsync("有效時間範圍");
    }, context.CancellationToken);

    private sealed class DeviceResponse(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Router", "router.example", ["example.net"], false, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }

    private sealed class History : IPingHistoryClient
    {
        public PingHistoryQuery? LastQuery { get; private set; }
        public bool Empty { get; set; }
        public Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, CancellationToken token)
        {
            LastQuery = query;
            if (Empty) return Task.FromResult<PingHistoryPage?>(new([], false, [], 1, 50, 0, [], false, null));
            DateTimeOffset at = query.From.AddHours(1);
            PingHistorySample[] samples = [new(at, at, PingOutcome.Success, true, 12, "127.0.0.1"),
                new(at.AddMinutes(1), at.AddMinutes(1), PingOutcome.Timeout, false, null, "127.0.0.1")];
            if (query.Descending) Array.Reverse(samples);
            PingHistoryBucket[] buckets = [new(at, 2, 1, 1, 0, 0, 0, 0, 0, 12, 12, 12, false, at.AddMinutes(1))];
            return Task.FromResult<PingHistoryPage?>(new([new("router.example", "central"), new("example.net", "central", "eth0")], false,
                samples, 1, 50, 2, buckets, false, at));
        }
    }
}
