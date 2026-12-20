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
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Guid id = Guid.CreateVersion7();
        Queued queued = new(id);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISpeedHistoryClient>(); services.AddSingleton<ISpeedHistoryClient>(queued);
                services.RemoveAll<ISpeedCancellation>(); services.AddSingleton<ISpeedCancellation>(queued);
            });
        });
        using HttpClient admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(admin, "admin", token);
        const string historyUrl = "/speed-tests?hours=168&page=2";
        string url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(historyUrl, "run", id.ToString("D"));
        using HttpResponseMessage page = await admin.GetAsync(url, token);
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "speed-cancel");
        Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
        using (HttpResponseMessage rejected = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
            Assert.Contains("請先確認取消影響", WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync(token)));
        Assert.IsFalse(queued.Cancelled);
        fields["Input.Confirm"] = "true";
        using (HttpResponseMessage cancelled = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
        {
            Assert.AreEqual(HttpStatusCode.Redirect, cancelled.StatusCode);
            Assert.AreEqual(new Uri(admin.BaseAddress!, url), new Uri(admin.BaseAddress!, cancelled.Headers.Location!));
        }
        Assert.IsTrue(queued.Cancelled);
        using HttpResponseMessage result = await admin.GetAsync(url, token);
        AngleSharp.Html.Dom.IHtmlDocument completed = await new HtmlParser().ParseDocumentAsync(await result.Content.ReadAsStringAsync(token), token);
        Assert.Contains("已取消", completed.Body!.TextContent);
        Assert.AreEqual(historyUrl, completed.QuerySelector("[aria-labelledby='speed-run'] a")?.GetAttribute("href"));
    }, context.CancellationToken);

    [TestMethod]
    public Task DetailsShowCoordinatesOnlyWhenAvailable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid populated = Guid.CreateVersion7(); Guid missing = Guid.CreateVersion7(); Guid partialRun = Guid.CreateVersion7();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ISpeedHistoryClient>();
                    services.AddSingleton<ISpeedHistoryClient>(new History(populated, missing, partialRun));
                });
            });
            using HttpClient guest = PingTestSite.Client(web);
            using HttpResponseMessage visible = await guest.GetAsync($"/speed-tests?run={populated:D}", token);
            Assert.AreEqual(HttpStatusCode.OK, visible.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument preview = await new HtmlParser().ParseDocumentAsync(await visible.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(4, preview.QuerySelectorAll(".run-history tbody td").Length);
            Assert.Contains("240", preview.QuerySelector(".run-history")!.TextContent);
            Assert.Contains("115", preview.QuerySelector(".run-history")!.TextContent);
            Assert.IsNull(preview.QuerySelector("[aria-labelledby='speed-run'], a[href*='settings/speed'], .run-history a"));
            Assert.DoesNotContain("25.033", preview.Body!.TextContent);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (HttpResponseMessage english = await reader.GetAsync($"/speed-tests/{populated:D}", token))
                Assert.Contains("Server coordinates", WebUtility.HtmlDecode(await english.Content.ReadAsStringAsync(token)));
            reader.DefaultRequestHeaders.AcceptLanguage.Clear();
            reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using (HttpResponseMessage simplified = await reader.GetAsync($"/speed-tests/{populated:D}", token))
                Assert.Contains("测速明细", WebUtility.HtmlDecode(await simplified.Content.ReadAsStringAsync(token)));
            reader.DefaultRequestHeaders.AcceptLanguage.Clear();
            async Task<string> Coordinate(Guid id)
            {
                using HttpResponseMessage response = await reader.GetAsync($"/speed-tests/{id:D}", token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                return document.QuerySelector("[aria-labelledby='speed-run']")!.TextContent;
            }
            using HttpResponseMessage history = await reader.GetAsync("/speed-tests?hours=168", token);
            AngleSharp.Html.Dom.IHtmlDocument list = await new HtmlParser().ParseDocumentAsync(await history.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(5, list.QuerySelectorAll(".run-history tbody td").Length);
            Assert.Contains("12", list.QuerySelector(".run-latency")!.TextContent);
            Assert.AreEqual(2, list.QuerySelectorAll($"a[href='/speed-tests?hours=168&page=1&run={populated:D}']").Length);
            Assert.Contains("25.033, 121.5654", await Coordinate(populated));
            string partialDetails = await Coordinate(partialRun);
            Assert.Contains("取樣時間不足", partialDetails);
            Assert.Contains("趨勢圖保留已測得的數值", partialDetails);
            Assert.DoesNotContain("short_sample", partialDetails);
            string noServer = await Coordinate(missing);
            Assert.DoesNotContain("測速伺服器座標", noServer);
            Assert.Contains("找不到測速伺服器", noServer);
            using HttpResponseMessage unavailable = await reader.GetAsync($"/speed-tests/{Guid.CreateVersion7():D}", token);
            Assert.AreEqual(HttpStatusCode.OK, unavailable.StatusCode);
            Assert.Contains("找不到", WebUtility.HtmlDecode(await unavailable.Content.ReadAsStringAsync(token)));
        }, context.CancellationToken);

    private sealed class History(Guid populated, Guid missing, Guid partialRun) : ISpeedHistoryClient
    {
        public Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SpeedRunSummary latest = new(populated, now, now, now, true, SpeedTestState.Success, "central", null, 240, 115, 12, null, false);
            return Task.FromResult(new SpeedHistoryPage([latest], 1, query.Page, 50, [latest], false, null) { LatestSuccessfulRun = latest });
        }
        public Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token)
        {
            if (id != populated && id != missing && id != partialRun) return Task.FromResult<SpeedRunDetails?>(null);
            SpeedRunSummary summary = new(id, DateTimeOffset.UtcNow, null, null, true, id == populated ? SpeedTestState.Success : SpeedTestState.NoServer,
                "central", null, null, null, null, null, false);
            if (id == partialRun)
                return Task.FromResult<SpeedRunDetails?>(new(summary with { State = SpeedTestState.Partial, DownloadMbps = 112, UploadMbps = 54 },
                    200, 45, "Speedtest.net", null, null, null, null, null, "short_sample"));
            return Task.FromResult<SpeedRunDetails?>(new(summary, 200, 45, "Speedtest.net", null, null, null,
                id == populated ? 25.033 : null, id == populated ? 121.5654 : null, null));
        }
    }

    private sealed class Queued(Guid id) : ISpeedHistoryClient, ISpeedCancellation
    {
        public bool Cancelled { get; private set; }
        public Task<bool> CancelAsync(Guid runId, CancellationToken token) { Cancelled = runId == id; return Task.FromResult(Cancelled); }
        public Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token) =>
            Task.FromResult(new SpeedHistoryPage([], 0, query.Page, 50, [], false, null));
        public Task<SpeedRunDetails?> GetAsync(Guid runId, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SpeedRunSummary summary = new(id, now, null, null, true, Cancelled ? SpeedTestState.Cancelled : SpeedTestState.Queued,
                "central", null, null, null, null, null, false);
            return Task.FromResult<SpeedRunDetails?>(runId == id ? new(summary, 200, 45, "Speedtest.net", null, null, null, null, null, null) : null);
        }
    }
}
