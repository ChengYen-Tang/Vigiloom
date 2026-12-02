using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Agent;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Events;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NotificationPageTests(TestContext context)
{
    [TestMethod]
    public Task ReaderCanFilterNotificationsWithoutRenderingHtml() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var data = new Notifications();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<INotificationReader>();
                services.AddSingleton<INotificationReader>(data);
                services.AddHttpClient("security", client => client.BaseAddress = new Uri("http://test-security"))
                    .ConfigurePrimaryHttpMessageHandler(() => new EvidenceOperations());
                services.AddHttpClient<HostLogEvidenceReader>().ConfigurePrimaryHttpMessageHandler(() => new EvidenceOperations());
                services.AddHttpClient<RemoteTimelineReader>(client => client.BaseAddress = new Uri("http://test-operations"))
                    .ConfigurePrimaryHttpMessageHandler(() => new EvidenceOperations());
            });
        });
        using var anonymous = PingTestSite.Client(web);
        using (var denied = await anonymous.GetAsync("/notifications", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
        using var reader = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        using var ping = await reader.GetAsync("/notifications?source=ping", token);
        Assert.AreEqual(HttpStatusCode.OK, ping.StatusCode);
        var document = await new HtmlParser().ParseDocumentAsync(await ping.Content.ReadAsStringAsync(token), token);
        Assert.Contains("Ping 無法連線", document.Body!.TextContent);
        Assert.DoesNotContain("行為規則命中", document.Body.TextContent);
        Assert.IsNull(document.QuerySelector(".notifications-table script"));
        Assert.Contains("<script>alert(1)</script>", document.Body.TextContent);
        Assert.Contains("192.0.2.1", document.Body.TextContent);
        Assert.Contains("此處的紀錄不代表通知已送達", document.Body.TextContent);
        Assert.Contains("尚未恢復", document.Body.TextContent);
        foreach (IElement resourceLink in document.QuerySelectorAll(".notifications-table a"))
            Assert.AreEqual($"/devices/{data.Device:D}?list=%2Fnotifications%3Fsource%3Dping", resourceLink.GetAttribute("href"));
        const string list = "/notifications?source=sigma&page=2&alertPage=3";
        using HttpResponseMessage sigma = await reader.GetAsync(list, token);
        IDocument sigmaDocument = await new HtmlParser().ParseDocumentAsync(await sigma.Content.ReadAsStringAsync(token), token);
        Assert.IsNull(sigmaDocument.QuerySelector("#alert-episodes"));
        Assert.AreEqual(1, data.EpisodeRequests);
        string evidencePath = $"/devices/{data.Device:D}/host-logs/{data.Agent:D}/{data.Message:D}";
        string? link = sigmaDocument.QuerySelector($"a[href^='{evidencePath}?']")?.GetAttribute("href");
        Assert.IsNotNull(link);
        using HttpResponseMessage evidence = await reader.GetAsync(link, token);
        IDocument evidencePage = await new HtmlParser().ParseDocumentAsync(await evidence.Content.ReadAsStringAsync(token), token);
        Assert.AreEqual("Fixture event", evidencePage.QuerySelector(".evidence-content")?.TextContent);
        Assert.IsNotNull(evidencePage.QuerySelector($".evidence-links a[href='{list}']"));
        Assert.IsNotNull(evidencePage.QuerySelector($".evidence-links a[href='/devices/{data.Device:D}?tab=logs#host-monitoring']"));
        foreach (string other in new[] { "//example.invalid/events", "/events-other", "/account/login" })
        {
            using HttpResponseMessage response = await reader.GetAsync(evidencePath + "?list=" + Uri.EscapeDataString(other), token);
            IDocument direct = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.HasCount(1, direct.QuerySelectorAll(".evidence-links a"));
            Assert.IsNotNull(direct.QuerySelector($".evidence-links a[href='/devices/{data.Device:D}?tab=logs#host-monitoring']"));
        }
        string rulePath = $"/events/rules/{data.Rule:D}";
        string? ruleLink = sigmaDocument.QuerySelector($"a[href^='{rulePath}?']")?.GetAttribute("href");
        Assert.IsNotNull(ruleLink);
        using HttpResponseMessage ruleResponse = await reader.GetAsync(ruleLink, token);
        IDocument rule = await new HtmlParser().ParseDocumentAsync(await ruleResponse.Content.ReadAsStringAsync(token), token);
        Assert.AreEqual("Routine service status", rule.QuerySelector(".evidence-panel pre")?.TextContent);
        Assert.IsNotNull(rule.QuerySelector($".evidence-page a[href='{list}']"));
        using HttpResponseMessage fallback = await reader.GetAsync(rulePath + "?list=%2Fnotifications-other", token);
        IDocument fallbackPage = await new HtmlParser().ParseDocumentAsync(await fallback.Content.ReadAsStringAsync(token), token);
        Assert.IsNotNull(fallbackPage.QuerySelector(".evidence-page a[href='/notifications']"));
        using var invalid = await reader.GetAsync("/notifications?from=2026-11-03&to=2026-11-01", token);
        Assert.Contains("開始日期不能晚於結束日期", (await new HtmlParser().ParseDocumentAsync(await invalid.Content.ReadAsStringAsync(token), token)).Body!.TextContent);
    }, context.CancellationToken);

    private sealed class EvidenceOperations : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = request.RequestUri!.AbsolutePath.StartsWith("/internal/v1/sigma/evidence/", StringComparison.Ordinal)
                    ? JsonContent.Create(new Vigiloom.Contracts.Intelligence.SigmaEvidence(Guid.CreateVersion7(), "rules/status.yml", "Routine service status", [], false, null))
                    : JsonContent.Create(new HostLogEvidenceView("fixture", 1, DateTimeOffset.UtcNow, "Fixture event")) });
    }

    private sealed class Notifications : INotificationReader
    {
        public Guid Device { get; } = Guid.CreateVersion7();
        public Guid Agent { get; } = Guid.CreateVersion7();
        public Guid Message { get; } = Guid.CreateVersion7();
        public Guid Rule { get; } = Guid.CreateVersion7();
        public int EpisodeRequests { get; private set; }
        public Task<NotificationPage> GetRecentAsync(NotificationQuery query, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            NotificationView[] records = [new(Guid.CreateVersion7(), Guid.CreateVersion7(), "ping", now, "Ping 無法連線", "<script>alert(1)</script>", Device, null, null, null),
                new(Guid.CreateVersion7(), Guid.CreateVersion7(), "sigma", now, "行為規則命中", "需要調查", Device, Agent, Message, Rule)];
            return Task.FromResult(new NotificationPage(records.Where(x => query.Source is null || x.Source == query.Source).ToArray(), query.Page, false));
        }
        public Task<AlertEpisodePage> GetEpisodesAsync(NotificationQuery query, CancellationToken token)
        {
            EpisodeRequests++;
            return Task.FromResult(new AlertEpisodePage(
                [new(Guid.CreateVersion7(), "ping", Device, "192.0.2.1", null, DateTimeOffset.UtcNow, null, null)], query.Page, false));
        }
    }
}
