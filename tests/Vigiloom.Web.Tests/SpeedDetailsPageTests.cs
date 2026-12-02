using System.Net;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SpeedDetailsPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanCancelQueuedMeasurement() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var id = Guid.CreateVersion7();
        var queued = new Queued(id);
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISpeedHistoryClient>(); services.AddSingleton<ISpeedHistoryClient>(queued);
                services.RemoveAll<ISpeedCancellation>(); services.AddSingleton<ISpeedCancellation>(queued);
            });
        });
        using var admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(admin, "admin", token);
        const string historyUrl = "/speed-tests?search=central&sort=download&page=2";
        string url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString($"/speed-tests/{id:D}", "returnUrl", historyUrl);
        using var page = await admin.GetAsync(url, token);
        var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "speed-cancel");
        var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
        using (var rejected = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
            Assert.Contains("請先確認取消影響", WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync(token)));
        Assert.IsFalse(queued.Cancelled);
        fields["Input.Confirm"] = "true";
        using (HttpResponseMessage cancelled = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
        {
            Assert.AreEqual(HttpStatusCode.Redirect, cancelled.StatusCode);
            Assert.AreEqual(new Uri(admin.BaseAddress!, url), new Uri(admin.BaseAddress!, cancelled.Headers.Location!));
        }
        Assert.IsTrue(queued.Cancelled);
        using var result = await admin.GetAsync(url, token);
        AngleSharp.Html.Dom.IHtmlDocument completed = await new HtmlParser().ParseDocumentAsync(await result.Content.ReadAsStringAsync(token), token);
        Assert.Contains("已取消", completed.Body!.TextContent);
        Assert.AreEqual(historyUrl, completed.QuerySelector("main > a")!.GetAttribute("href"));
        Assert.AreEqual(url, document.QuerySelector(".device-alert a")!.GetAttribute("href"));
    }, context.CancellationToken);

    [TestMethod]
    public Task DetailsShowCoordinatesOnlyWhenAvailable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var populated = Guid.CreateVersion7(); var missing = Guid.CreateVersion7();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ISpeedHistoryClient>();
                    services.AddSingleton<ISpeedHistoryClient>(new History(populated, missing));
                });
            });
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (var english = await reader.GetAsync($"/speed-tests/{populated:D}", token))
                Assert.Contains("Server coordinates", WebUtility.HtmlDecode(await english.Content.ReadAsStringAsync(token)));
            reader.DefaultRequestHeaders.AcceptLanguage.Clear();
            reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using (var simplified = await reader.GetAsync($"/speed-tests/{populated:D}", token))
                Assert.Contains("测速结果", WebUtility.HtmlDecode(await simplified.Content.ReadAsStringAsync(token)));
            reader.DefaultRequestHeaders.AcceptLanguage.Clear();
            async Task<string> Coordinate(Guid id)
            {
                using var response = await reader.GetAsync($"/speed-tests/{id:D}", token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                return document.QuerySelectorAll("dl div").Single(row => row.QuerySelector("dt")?.TextContent == "伺服器座標").QuerySelector("dd")!.TextContent.Trim();
            }
            Assert.AreEqual("25.033, 121.5654", await Coordinate(populated));
            Assert.AreEqual("目前無資料", await Coordinate(missing));
            using (var response = await reader.GetAsync($"/speed-tests/{missing:D}", token))
            {
                var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                var isp = document.QuerySelectorAll("dl div").Single(row => row.QuerySelector("dt")?.TextContent == "測速端 ISP");
                Assert.AreEqual("目前無資料", isp.QuerySelector("dd")!.TextContent.Trim());
                Assert.Contains("此測試未完整完成", document.Body!.TextContent);
            }
            using var unavailable = await reader.GetAsync($"/speed-tests/{Guid.CreateVersion7():D}", token);
            Assert.AreEqual(HttpStatusCode.OK, unavailable.StatusCode);
            Assert.Contains("找不到", WebUtility.HtmlDecode(await unavailable.Content.ReadAsStringAsync(token)));
        }, context.CancellationToken);

    private sealed class History(Guid populated, Guid missing) : ISpeedHistoryClient
    {
        public Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token) => throw new NotSupportedException();
        public Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token)
        {
            if (id != populated && id != missing) return Task.FromResult<SpeedRunDetails?>(null);
            var summary = new SpeedRunSummary(id, DateTimeOffset.UtcNow, null, null, true, id == populated ? SpeedTestState.Success : SpeedTestState.NoServer,
                "central", null, null, null, null, null, false);
            return Task.FromResult<SpeedRunDetails?>(new(summary, 200, 45, "Speedtest.net", null, null, null,
                id == populated ? 25.033 : null, id == populated ? 121.5654 : null, null));
        }
    }

    private sealed class Queued(Guid id) : ISpeedHistoryClient, ISpeedCancellation
    {
        public bool Cancelled { get; private set; }
        public Task<bool> CancelAsync(Guid runId, CancellationToken token) { Cancelled = runId == id; return Task.FromResult(Cancelled); }
        public Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token) => throw new NotSupportedException();
        public Task<SpeedRunDetails?> GetAsync(Guid runId, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            var summary = new SpeedRunSummary(id, now, null, null, true, Cancelled ? SpeedTestState.Cancelled : SpeedTestState.Queued,
                "central", null, null, null, null, null, false);
            return Task.FromResult<SpeedRunDetails?>(runId == id ? new(summary, 200, 45, "Speedtest.net", null, null, null, null, null, null) : null);
        }
    }
}
