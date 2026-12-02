using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
public sealed class SpeedHistoryInteractionTests(TestContext context)
{
    [TestMethod]
    public Task ReaderCanFilterHistoryInServerAndWebAssembly() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var history = new History();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => { services.RemoveAll<ISpeedHistoryClient>(); services.AddSingleton<ISpeedHistoryClient>(history); });
        });
        web.UseKestrel(0); web.StartServer();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await page.RouteAsync("**/api/v1/speed-tests?*", async route =>
        {
            var query = QueryHelpers.ParseQuery(new Uri(route.Request.Url).Query);
            var requested = new SpeedHistoryQuery(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow,
                query["search"].FirstOrDefault(), query["sort"].FirstOrDefault() ?? "time", Page: int.TryParse(query["page"], out var number) ? number : 1);
            await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(await history.QueryAsync(requested, token)) });
        });
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/speed-tests");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator("main[data-runtime='Server']").WaitForAsync(new() { Timeout = 60000 });
        await Assertions.Expect(page.Locator(".device-table-wrap tbody tr")).ToHaveCountAsync(2);
        await AssertSpeedChartAsync(page);
        Assert.Contains("—", await page.Locator(".device-table-wrap tbody tr").Last.InnerTextAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "下一頁" }).ClickAsync();
        await page.GetByRole(AriaRole.Cell, new() { Name = "50 Mbps", Exact = true }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "上一頁" }).ClickAsync();
        await Assertions.Expect(page.Locator(".device-table-wrap tbody tr").First).ToContainTextAsync("80 Mbps");
        await page.Locator("#speed-search").FillAsync("does-not-match");
        await page.GetByRole(AriaRole.Button, new() { Name = "套用篩選" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("search=does-not-match(?:&|$)"));
        await page.GetByText("這段時間沒有符合條件的測速紀錄。", new() { Exact = false }).WaitForAsync();
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await page.Locator("main[data-runtime='WebAssembly']").WaitForAsync(new() { Timeout = 60000 });
        await Assertions.Expect(page.Locator("#speed-search")).ToHaveValueAsync("does-not-match");
        await page.Locator("#speed-search").FillAsync("router");
        await page.GetByRole(AriaRole.Button, new() { Name = "套用篩選" }).ClickAsync();
        await page.GetByText("這段時間沒有符合條件的測速紀錄。", new() { Exact = false }).WaitForAsync();
        await page.Locator("#speed-search").FillAsync("speedtest");
        await page.GetByRole(AriaRole.Button, new() { Name = "套用篩選" }).ClickAsync();
        await Assertions.Expect(page.Locator(".device-table-wrap tbody tr")).ToHaveCountAsync(2);
        await AssertSpeedChartAsync(page);
        await page.GetByRole(AriaRole.Button, new() { Name = "下一頁" }).ClickAsync();
        await page.GetByRole(AriaRole.Cell, new() { Name = "50 Mbps", Exact = true }).WaitForAsync();
        await page.GoBackAsync();
        await Assertions.Expect(page.Locator(".device-table-wrap tbody tr").First).ToContainTextAsync("80 Mbps");
        await Assertions.Expect(page.Locator("#speed-search")).ToHaveValueAsync("speedtest");
    }, context.CancellationToken);

    private static async Task AssertSpeedChartAsync(IPage page)
    {
        await Assertions.Expect(page.Locator("main table")).ToHaveCountAsync(1);
        var table = page.GetByRole(AriaRole.Table);
        await Assertions.Expect(table.GetByRole(AriaRole.Columnheader)).ToHaveTextAsync(new[] { "時間（UTC）", "下載速度", "上傳速度" });
        await Assertions.Expect(table.Locator("tbody tr").First.Locator("td").Nth(1)).ToHaveTextAsync("80 Mbps");
        await Assertions.Expect(table.Locator("tbody tr").First.Locator("td").Nth(2)).ToHaveTextAsync("20 Mbps");
        await Assertions.Expect(page.Locator(".time-series-chart")).ToHaveCountAsync(1);
        await page.WaitForFunctionAsync("""
            () => {
                const el = document.querySelector('.time-series-chart [role=img] > div');
                const options = el && window.echarts?.getInstanceByDom(el)?.getOption();
                if (!options || options.series.length !== 2) return false;
                const [download, upload] = options.series;
                return options.xAxis.length === 1 && options.yAxis.length === 1
                    && download.name === '下載' && upload.name === '上傳'
                    && download.data[0][1] === 80 && upload.data[0][1] === 20
                    && download.data[1][1] === null && upload.data[1][1] === null
                    && !download.connectNulls && !upload.connectNulls;
            }
            """);
    }

    private sealed class History : ISpeedHistoryClient
    {
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        public Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token)
        {
            SpeedRunSummary[] items = [new(Guid.CreateVersion7(), now, now, now, true, SpeedTestState.Success, "central", "speedtest.example", 80, 20, 4, 1024, false),
                new(Guid.CreateVersion7(), now.AddMinutes(1), now, now, true, SpeedTestState.NoServer, "central", "speedtest.example", null, null, null, null, false),
                new(Guid.CreateVersion7(), now.AddMinutes(2), now, now, true, SpeedTestState.Success, "central", "speedtest.example", 50, 10, 4, 1024, false),
                new(Guid.CreateVersion7(), now.AddMinutes(3), now, now, true, SpeedTestState.Success, "central", "speedtest.example", 70, 30, 4, 1024, false)];
            var selected = items.Where(item => string.IsNullOrWhiteSpace(query.Search) || item.Server!.Contains(query.Search, StringComparison.OrdinalIgnoreCase)).ToArray();
            return Task.FromResult(new SpeedHistoryPage(selected.Skip((query.Page - 1) * 2).Take(2).ToArray(), selected.Length, query.Page, 2, selected, false, now));
        }
        public Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token) => Task.FromResult<SpeedRunDetails?>(null);
    }
}
