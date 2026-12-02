using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.Events;
using Vigiloom.Web.Operations;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class YaraProgressTests(TestContext context)
{
    [TestMethod]
    public Task ShowsPendingRunningAndCompletedRemoteScans() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        YaraScanJob[] jobs = [];
        var device = Guid.CreateVersion7();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Services:Identity:Url"] = identity.Address, ["Services:Security:Url"] = "http://security",
                    ["Services:Resources:Url"] = "http://resources", ["Services:Operations:Url"] = "http://operations", ["Hangfire:Enabled"] = "false" }));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new ScanHandler(() => jobs));
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(device));
                services.AddHttpClient<AuditRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => new OperationsHandler());
                services.AddHttpClient<RemoteTimelineReader>().ConfigurePrimaryHttpMessageHandler(() => new OperationsHandler());
            });
        });
        var now = DateTimeOffset.UtcNow;
        var agent = Guid.CreateVersion7();
        var actor = Guid.CreateVersion7();
        YaraScanJob Create(string path, DateTimeOffset? started, YaraScanReport? result) =>
            new(Guid.CreateVersion7(), agent, device, actor, new(path, "rule test { condition: true }", 1024, 30), now, result, started);
        jobs = [Create("/pending", null, null), Create("/running", now, null),
            Create("/finished", now, new(YaraScanOutcome.Completed, "", "", false, now))];
        using var reader = PingTestSite.Client(factory);
        await PingTestSite.LoginAsync(reader, "reader", token);
        reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var group = Guid.CreateVersion7();
        using var response = await reader.GetAsync($"/devices/{device:D}/yara-scans?group={group:D}", token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var articles = document.QuerySelectorAll("article").ToDictionary(x => x.QuerySelector("h3")!.TextContent.Trim());
        Assert.IsNotNull(document.QuerySelector($"a[href='/devices/{device:D}?tab=detections&group={group:D}#host-monitoring']"));
        Assert.Contains("Waiting for the Agent", articles["/pending"].TextContent);
        var refresh = articles["/pending"].QuerySelector("a[data-enhance-nav='false']")!;
        Assert.AreEqual($"/devices/{device:D}/yara-scans?scan={jobs[0].Id:D}&group={group:D}", refresh.GetAttribute("href"));
        Assert.Contains("Scan in progress", articles["/running"].TextContent);
        Assert.Contains("Completed", articles["/finished"].TextContent);
        Assert.IsNull(articles["/finished"].QuerySelector("a[data-enhance-nav='false']"));
        Assert.DoesNotContain("Scan in progress", articles["/finished"].TextContent);
    }, context.CancellationToken);

    private sealed class ScanHandler(Func<YaraScanJob[]> jobs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(jobs()) });
    }
    private sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, now, now, "v1")) });
        }
    }
    private sealed class OperationsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AuditRetentionSnapshot(365, "v1")) });
    }
}
