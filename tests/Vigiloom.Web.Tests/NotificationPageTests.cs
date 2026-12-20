using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NotificationPageTests(TestContext context)
{
    [TestMethod]
    public Task ReaderCanPageNotificationsWithoutRenderingHtml() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Notifications data = new();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<INotificationReader>();
                services.AddSingleton<INotificationReader>(data);
            });
        });
        using HttpClient anonymous = PingTestSite.Client(web);
        using (HttpResponseMessage denied = await anonymous.GetAsync("/notifications", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
        using HttpClient reader = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        using HttpResponseMessage response = await reader.GetAsync("/notifications?line=true&deliveryPage=2", token);
        response.EnsureSuccessStatusCode();
        IDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        IElement? table = document.QuerySelector("[data-workspace-dialog] table");
        Assert.IsNotNull(table);
        Assert.IsNull(document.QuerySelector(".line-recent"));
        Assert.IsNull(document.QuerySelector("a[href^='/settings/line']"));
        Assert.Contains("Ping 無法連線", table.TextContent);
        Assert.Contains("行為規則命中", table.TextContent);
        Assert.IsNull(table.QuerySelector("script"));
        Assert.Contains("<script>alert(1)</script>", table.QuerySelector("details:not([open]) .log-text")!.TextContent);
        Assert.AreEqual("Service health recovered", table.QuerySelector(".status-mark.good")!.TextContent);
        Assert.Contains("Check: ", table.QuerySelectorAll("details:not([open])").Last().TextContent);
        Assert.AreEqual(2, data.RequestedPage);
        Assert.IsNotNull(document.QuerySelector("a[href$='deliveryPage=1']"));
    }, context.CancellationToken);

    private sealed class Notifications : INotificationReader
    {
        public Guid Device { get; } = Guid.CreateVersion7();
        public Guid Agent { get; } = Guid.CreateVersion7();
        public Guid Message { get; } = Guid.CreateVersion7();
        public Guid Rule { get; } = Guid.CreateVersion7();
        public int RequestedPage { get; private set; }
        public Task<NotificationPage> GetRecentAsync(NotificationQuery query, CancellationToken token)
        {
            RequestedPage = query.Page;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            NotificationView[] records = [new(Guid.CreateVersion7(), Guid.CreateVersion7(), "ping", now, "Ping 無法連線", "<script>alert(1)</script>", Device, null, null, null),
                new(Guid.CreateVersion7(), Guid.CreateVersion7(), "sigma", now, "行為規則命中", "需要調查", Device, Agent, Message, Rule),
                new(Guid.CreateVersion7(), Guid.CreateVersion7(), "service-health", now, "Service health recovered", $"Check: {Rule:D}", null, null, null, null)];
            return Task.FromResult(new NotificationPage(records.Where(x => query.Source is null || x.Source == query.Source).ToArray(), query.Page, false));
        }
        public Task<AlertEpisodePage> GetEpisodesAsync(NotificationQuery query, CancellationToken token) =>
            Task.FromResult(new AlertEpisodePage(
                [new(Guid.CreateVersion7(), "ping", Device, "192.0.2.1", null, DateTimeOffset.UtcNow, null, null)], query.Page, false));
    }
}
