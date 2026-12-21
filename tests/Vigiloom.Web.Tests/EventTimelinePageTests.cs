using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Infrastructure.Clients.Activity;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Events;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class EventTimelinePageTests(TestContext context)
{
    [TestMethod]
    public Task DisplaysEmptyResultsAndRejectsInvertedDates() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => new Groups());
                    services.AddHttpClient<RemoteResourceNames>().ConfigurePrimaryHttpMessageHandler(() => new Names());
                    services.AddSingleton<IVulnerabilityClient>(new Findings());
                    services.AddHttpClient<RemoteTimelineReader>().ConfigurePrimaryHttpMessageHandler(() => new Timeline());
                });
            });
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            using (HttpResponseMessage response = await reader.GetAsync("/events", token))
            {
                response.EnsureSuccessStatusCode();
                Assert.Contains("這段時間沒有事件", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token)));
            }
            using HttpResponseMessage group = await reader.GetAsync($"/events?group={Groups.Id:D}", token);
            group.EnsureSuccessStatusCode();
            string html = WebUtility.HtmlDecode(await group.Content.ReadAsStringAsync(token));
            Assert.Contains("QA", html);
            Assert.Contains($"name=\"group\" value=\"{Groups.Id:D}\"", html);
            using HttpResponseMessage filtered = await reader.GetAsync($"/events?group={Groups.Id:D}&source=inventory&search=package&page=2", token);
            filtered.EnsureSuccessStatusCode();
            AngleSharp.Dom.IDocument document = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await filtered.Content.ReadAsStringAsync(token), token);
            string next = document.QuerySelector(".event-navigation a")!.GetAttribute("href")!;
            Assert.Contains($"group={Groups.Id:D}", next);
            Assert.Contains("source=inventory", next);
            Assert.Contains("page=2&selection=1&until=", next);
            Assert.Contains("search=package", next);
            using HttpResponseMessage second = await reader.GetAsync(next, token);
            Assert.Contains("package B evidence", WebUtility.HtmlDecode(await second.Content.ReadAsStringAsync(token)));
            using HttpResponseMessage logs = await reader.GetAsync("/events?source=host-log", token);
            logs.EnsureSuccessStatusCode();
            document = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await logs.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IHtmlCollection<AngleSharp.Dom.IElement> entries = document.QuerySelectorAll("#timeline li");
            Assert.HasCount(2, entries);
            Assert.Contains("QA host", entries[0].TextContent);
            Assert.Contains("11:32:10 收件", entries[0].TextContent);
            Assert.Contains("journal", entries[0].TextContent);
            Assert.AreEqual("network ready", entries[0].QuerySelector(".event-preview")!.TextContent);
            Assert.AreEqual("QA host", document.QuerySelector(".event-target")!.TextContent);
            string related = document.QuerySelector("a[href*='/host-logs/']")!.GetAttribute("href")!;
            Assert.Contains("timeline=/events?source=host-log&page=1&selection=0&until=", WebUtility.UrlDecode(related));
            Assert.Contains("#event-controls", WebUtility.UrlDecode(related));
            Assert.Contains("daemon stopped", entries[1].TextContent);
            Assert.IsNull(entries[1].QuerySelector("script"));

            using HttpResponseMessage security = await reader.GetAsync("/security?source=vulnerability", token);
            security.EnsureSuccessStatusCode();
            document = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await security.Content.ReadAsStringAsync(token), token);
            Assert.Contains("未分級", document.QuerySelector(".risk-key")!.TextContent);
            Assert.Contains("無法判定風險高低", document.QuerySelector(".risk-summary")!.TextContent);
            Assert.Contains("目前待修補漏洞 · —", document.QuerySelector(".analysis h2")!.TextContent);
            Assert.Contains("評估範圍不完整", document.QuerySelector(".analysis")!.TextContent);
            Assert.Contains($"/devices/{Groups.Id:D}/vulnerabilities", document.QuerySelector(".analysis a")!.GetAttribute("href")!);
            Assert.IsNull(document.QuerySelector(".risk-summary .segments"));
            Assert.IsNull(document.QuerySelector(".risk-key .good"));

            using HttpResponseMessage inverted = await reader.GetAsync($"/api/v1/events?groupId={Groups.Id:D}&from=2026-11-22T00:00:00Z&until=2026-11-21T00:00:00Z", token);
            Assert.AreEqual(HttpStatusCode.BadRequest, inverted.StatusCode);
        }, context.CancellationToken);

    private sealed class Groups : HttpMessageHandler
    {
        public static readonly Guid Id = Guid.CreateVersion7();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new GroupPage(
                [new GroupDetails(Id, "QA", null, 0, 0, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "1")], 1, 50, 1)) });
    }
    private sealed class Names : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ResourceNameQuery? input = await request.Content!.ReadFromJsonAsync<ResourceNameQuery>(token);
            Assert.IsNotNull(input);
            Assert.HasCount(1, input.DeviceIds);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResourceNames(new() { [Groups.Id] = "QA host" }, [])) };
        }
    }

    private sealed class Findings : IVulnerabilityClient
    {
        public Task<CurrentVulnerabilityPage?> GetCurrentAsync(Guid deviceId, int page, string? search, int? state, CancellationToken token, int gapPage = 1, string? rankingVersion = null) =>
            Task.FromResult<CurrentVulnerabilityPage?>(new(VulnerabilityCoverageStatus.Current, 1, 1, [], 1, false));

        public Task<VulnerabilityHistoryPage?> GetHistoryAsync(Guid deviceId, Guid findingId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private sealed class Timeline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            DateTimeOffset received = new(2026, 12, 19, 11, 32, 10, TimeSpan.Zero);
            string? source = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query).GetValueOrDefault("source");
            EventTimelineEntry[] rows = source switch
            {
                "inventory" => [
                    new("inventory", received, Groups.Id, "device", "package A", "package A evidence", "/devices"),
                    new("inventory", received, Groups.Id, "device", "package B", "package B evidence", "/devices")],
                "host-log" => [
                    new("host-log", received, Groups.Id, "device", "主機日誌：journal", "network ready", $"/devices/{Groups.Id:D}/host-logs/{Guid.CreateVersion7():D}/{Guid.CreateVersion7():D}"),
                    new("host-log", received, Groups.Id, "device", "主機日誌：journal", "<script>daemon stopped</script>", "/devices")],
                "vulnerability" => [new("vulnerability", received, Groups.Id, "device", "CVE", "evidence", "/devices?search=CVE")],
                _ => []
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new EventTimelinePage(rows, 1, false, false)) });
        }
    }
}
