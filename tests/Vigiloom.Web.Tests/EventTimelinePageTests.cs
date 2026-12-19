using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Groups;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Events;
using Vigiloom.Web.Groups;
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
    private sealed class Timeline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(request.RequestUri!.Query.Contains("source=inventory", StringComparison.Ordinal)
                    ? new EventTimelinePage([
                        new("inventory", DateTimeOffset.UtcNow, Groups.Id, "device", "package A", "package A evidence", "/devices"),
                        new("inventory", DateTimeOffset.UtcNow, Groups.Id, "device", "package B", "package B evidence", "/devices")], 2, false, false)
                    : new EventTimelinePage([], 1, false, false)) });
    }
}
