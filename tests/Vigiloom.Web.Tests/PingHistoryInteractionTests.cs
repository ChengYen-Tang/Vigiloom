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
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Network;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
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
    public Task ReaderCanFilterAndSortHistoryInBothRuntimes() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var id = Guid.CreateVersion7();
        var history = new History();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPingHistoryClient>();
                services.AddSingleton<IPingHistoryClient>(history);
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceResponse(id));
            });
        });
        web.UseKestrel(0); web.StartServer();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await page.RouteAsync("**/api/v1/devices/*/ping/history?*", async route =>
        {
            var parameters = QueryHelpers.ParseQuery(new Uri(route.Request.Url).Query);
            var query = new PingHistoryQuery(id, DateTimeOffset.Parse(parameters["from"]!), DateTimeOffset.Parse(parameters["to"]!),
                parameters["target"].FirstOrDefault(), parameters["location"].ToString(), Descending: parameters["descending"] != "False");
            var result = await history.QueryAsync(query, token);
            await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(result) });
        });
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + $"/devices/{id:D}/ping-history");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        var panel = page.Locator(".ping-history[data-runtime='Server'][data-interactive='true']");
        await panel.WaitForAsync(new() { Timeout = 60000 });
        await panel.GetByRole(AriaRole.Cell, new() { Name = "12 ms", Exact = true }).WaitForAsync();
        await panel.GetByText("逾時", new() { Exact = true }).WaitForAsync();
        await panel.Locator(".time-series-chart svg").WaitForAsync();
        await panel.GetByLabel("搜尋目標或監測位置").FillAsync("does-not-match");
        await panel.GetByRole(AriaRole.Option, new() { Name = "example.net · central" }).WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await panel.GetByLabel("搜尋目標或監測位置").FillAsync("example.net");
        await panel.GetByRole(AriaRole.Option, new() { Name = "example.net · central" }).WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await panel.GetByLabel("時間排序").SelectOptionAsync("asc");
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await panel.GetByRole(AriaRole.Region, new() { Name = "Ping 歷史明細，可左右滑動" }).Locator("tbody tr").First
            .GetByRole(AriaRole.Cell, new() { Name = "12 ms", Exact = true }).WaitForAsync();
        Assert.IsFalse(history.LastQuery!.Descending);
        await panel.GetByLabel("開始日期（UTC）").FillAsync("2030-01-02");
        await panel.GetByLabel("結束日期（UTC）").FillAsync("2030-01-01");
        await panel.GetByRole(AriaRole.Button, new() { Name = "查詢", Exact = true }).ClickAsync();
        await panel.GetByRole(AriaRole.Alert).GetByText("開始日期不可晚於結束日期", new() { Exact = false }).WaitForAsync();
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        var wasm = page.Locator(".ping-history[data-runtime='WebAssembly'][data-interactive='true']");
        await wasm.WaitForAsync(new() { Timeout = 60000 });
        await wasm.GetByRole(AriaRole.Cell, new() { Name = "12 ms", Exact = true }).WaitForAsync();
        await wasm.Locator(".time-series-chart svg").WaitForAsync();
    }, context.CancellationToken);

    private sealed class DeviceResponse(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Router", "router.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "version")) });
    }

    private sealed class History : IPingHistoryClient
    {
        public PingHistoryQuery? LastQuery { get; private set; }
        public Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, CancellationToken token)
        {
            LastQuery = query;
            var at = query.From.AddHours(1);
            PingHistorySample[] samples = [new(at, at, PingOutcome.Success, true, 12, "127.0.0.1"),
                new(at.AddMinutes(1), at.AddMinutes(1), PingOutcome.Timeout, false, null, "127.0.0.1")];
            if (query.Descending) Array.Reverse(samples);
            PingHistoryBucket[] buckets = [new(at, 2, 1, 1, 0, 0, 0, 0, 0, 12, 12, 12, false, at.AddMinutes(1))];
            return Task.FromResult<PingHistoryPage?>(new([new("router.example", "central"), new("example.net", "central")], false,
                samples, 1, 50, 2, buckets, false, at));
        }
    }
}
