using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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
    public Task ReaderCanPageHistoryAndSeeBothDirectionsInOneChart() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        History history = new();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => { services.RemoveAll<ISpeedHistoryClient>(); services.AddSingleton<ISpeedHistoryClient>(history); });
        });
        web.UseKestrel(0); web.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/speed-tests");
        await Assertions.Expect(page.Locator(".run-history tbody tr")).ToHaveCountAsync(2);
        await Assertions.Expect(page.Locator(".run-history tbody a")).ToHaveCountAsync(0);
        await AssertSpeedChartAsync(page, canReadDetails: false);
        await page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".run-history tbody a")).ToHaveCountAsync(2);
        ILocator rows = page.Locator("main table tbody tr");
        await Assertions.Expect(rows).ToHaveCountAsync(2);
        await AssertSpeedChartAsync(page);
        await Assertions.Expect(rows.Last.Locator("td").Nth(1)).ToHaveTextAsync("—");
        await page.GetByRole(AriaRole.Link, new() { Name = "下一頁" }).ClickAsync();
        await Assertions.Expect(rows.First.Locator("td").Nth(1)).ToHaveTextAsync("50");
        await page.GetByRole(AriaRole.Link, new() { Name = "上一頁" }).ClickAsync();
        await Assertions.Expect(rows.First.Locator("td").Nth(1)).ToHaveTextAsync("80");
        await AssertSpeedChartAsync(page);

        await page.RouteAsync("**/Components/TimeSeriesChart*.js", route => route.AbortAsync());
        await page.ReloadAsync();
        ILocator fallback = page.Locator(".time-series-chart");
        await Assertions.Expect(fallback.GetByRole(AriaRole.Status)).ToHaveTextAsync("圖表暫時無法顯示", new() { Timeout = 30000 });
        await fallback.Locator("summary").ClickAsync();
        await Assertions.Expect(fallback.Locator("tbody tr")).ToHaveCountAsync(4);
    }, context.CancellationToken);

    private static async Task AssertSpeedChartAsync(IPage page, bool canReadDetails = true)
    {
        await Assertions.Expect(page.Locator("main table")).ToHaveCountAsync(1);
        ILocator table = page.GetByRole(AriaRole.Table);
        string[] headers = ["時間", "下載 (Mbps)", "上傳 (Mbps)", "結果"];
        await Assertions.Expect(table.GetByRole(AriaRole.Columnheader)).ToHaveTextAsync(canReadDetails ? [.. headers, "明細"] : headers);
        await Assertions.Expect(table.Locator("tbody tr").First.Locator("td").First).ToContainTextAsync("UTC");
        await Assertions.Expect(table.Locator("tbody tr").First.Locator("td").Nth(1)).ToHaveTextAsync("80");
        await Assertions.Expect(table.Locator("tbody tr").First.Locator("td").Nth(2)).ToHaveTextAsync("20");
        await Assertions.Expect(page.Locator(".time-series-chart")).ToHaveCountAsync(1);
        await page.WaitForFunctionAsync("""
            () => {
                const el = document.querySelector('.time-series-chart [role=img] > div');
                const options = el && window.echarts?.getInstanceByDom(el)?.getOption();
                if (!options || options.series.length !== 2) return false;
                const [download, upload] = options.series;
                return options.xAxis.length === 1 && options.yAxis.length === 1
                    && download.name === '下載' && upload.name === '上傳'
                    && download.data.every((point, i) => point[0] === upload.data[i][0])
                    && download.data[0][1] === 80 && upload.data[0][1] === 20
                    && download.data[1][1] === null && upload.data[1][1] === null
                    && download.data[2][1] === 50 && upload.data[2][1] === null
                    && download.data[3][1] === 70 && upload.data[3][1] === 30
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
                new(Guid.CreateVersion7(), now.AddMinutes(2), now, now, true, SpeedTestState.Partial, "central", "speedtest.example", 50, null, 4, 1024, false),
                new(Guid.CreateVersion7(), now.AddMinutes(3), now, now, true, SpeedTestState.Partial, "central", "speedtest.example", 70, 30, 4, 1024, false)];
            SpeedRunSummary[] selected = items.Where(item => string.IsNullOrWhiteSpace(query.Search) || item.Server!.Contains(query.Search, StringComparison.OrdinalIgnoreCase)).ToArray();
            return Task.FromResult(new SpeedHistoryPage(selected.Skip((query.Page - 1) * 2).Take(2).ToArray(), selected.Length, query.Page, 2, selected, false, now));
        }
        public Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token) => Task.FromResult<SpeedRunDetails?>(null);
    }
}
