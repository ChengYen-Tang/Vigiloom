using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.Activity;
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
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Events;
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
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        YaraScanJob[] jobs = [];
        Guid device = Guid.CreateVersion7();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Services:Identity:Url"] = identity.Address,
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                    ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1", ["Services:Security:Url"] = "http://security",
                    ["Services:Resources:Url"] = "http://resources", ["Services:Operations:Url"] = "http://operations", ["Hangfire:Enabled"] = "false" }));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new ScanHandler(() => jobs));
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(device));
                services.AddHttpClient<AuditRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => new OperationsHandler());
                services.AddHttpClient<RemoteTimelineReader>().ConfigurePrimaryHttpMessageHandler(() => new OperationsHandler());
            });
        });
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid agent = Guid.CreateVersion7();
        Guid actor = Guid.CreateVersion7();
        YaraScanJob Create(string path, DateTimeOffset? started, YaraScanReport? result) =>
            new(Guid.CreateVersion7(), agent, device, actor, new(path, "rule test { condition: true }", 1024, 30), now, result, started);
        jobs = [Create("/pending", null, null), Create("/running", now, null),
            Create("/finished", now, new(YaraScanOutcome.Completed, "", "", false, now))];
        using HttpClient reader = PingTestSite.Client(factory);
        await PingTestSite.LoginAsync(reader, "reader", token);
        reader.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        Guid group = Guid.CreateVersion7();
        using HttpResponseMessage response = await reader.GetAsync($"/devices/{device:D}/yara-scans?group={group:D}", token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        Dictionary<string, AngleSharp.Dom.IElement> rows = document.QuerySelectorAll("tbody tr")
            .Where(row => row.QuerySelector("td a") is not null).ToDictionary(row => row.QuerySelector("td a")!.TextContent.Trim());
        Assert.AreEqual("Queued", rows["/pending"].QuerySelector("td:nth-child(3)")!.TextContent);
        Assert.AreEqual("Running", rows["/running"].QuerySelector("td:nth-child(3)")!.TextContent);
        Assert.AreEqual("Completed", rows["/finished"].QuerySelector("td:nth-child(3)")!.TextContent);
        Assert.Contains($"scan={jobs[2].Id:D}", rows["/finished"].QuerySelector("td a")!.GetAttribute("href")!);
        Assert.IsNull(rows["/pending"].QuerySelector("form"));

        string list = $"/devices/{device:D}/yara-scans?group={group:D}";
        async Task<AngleSharp.Dom.IElement> DialogAsync(HttpClient client, string path)
        {
            using HttpResponseMessage page = await client.GetAsync(path, token);
            page.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument dom = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement dialog = dom.QuerySelector("dialog[data-workspace-dialog]")!;
            Assert.IsNull(dialog.QuerySelector("[role=dialog]"));
            return dialog;
        }

        AngleSharp.Dom.IElement denied = await DialogAsync(reader, list + "&create=true");
        Assert.IsNull(denied.QuerySelector("textarea, .scan-cancel"));
        AngleSharp.Dom.IElement result = await DialogAsync(reader, rows["/finished"].QuerySelector("td a")!.GetAttribute("href")!);
        Assert.Contains("YARA scan result", result.TextContent);
        Assert.IsNull(result.QuerySelector("table, .scan-cancel"));
        Assert.AreEqual(list, result.QuerySelector("[data-dialog-close]")!.GetAttribute("href"));

        using HttpClient admin = PingTestSite.Client(factory);
        await PingTestSite.LoginAsync(admin, "admin", token);
        AngleSharp.Dom.IElement history = await DialogAsync(admin, list);
        Assert.AreSequenceEqual(new[] { $"yara-cancel-{jobs[0].Id:D}", $"yara-cancel-{jobs[1].Id:D}" },
            history.QuerySelectorAll(".scan-cancel").Select(panel => panel.GetAttribute("data-live-detail")), SequenceOrder.InAnyOrder);
        AngleSharp.Dom.IElement rule = await DialogAsync(admin, list + $"&create=true&mode=rules&edit={agent:D}");
        Assert.AreEqual($"yara-delete-{agent:D}-V1", rule.QuerySelector("button[value=delete]")?.ParentElement?.GetAttribute("data-live-detail"));
        AngleSharp.Dom.IElement quick = await DialogAsync(admin, list + "&create=true");
        Assert.IsNotNull(quick.QuerySelector("select[name=rule]"));
        Assert.IsNotNull(quick.QuerySelector("input[name=path]"));
        async Task SubmitAsync(string mode, Dictionary<string, string> input)
        {
            string url = list + "&create=true&mode=" + mode;
            AngleSharp.Dom.IElement setup = await DialogAsync(admin, url);
            foreach (AngleSharp.Dom.IElement field in setup.QuerySelectorAll("form input[type=hidden][name]"))
                input[field.GetAttribute("name")!] = field.GetAttribute("value") ?? "";
            using HttpResponseMessage saved = await admin.PostAsync(url, new FormUrlEncodedContent(input), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Contains(mode == "rules" ? "mode=quick" : "mode=auto", saved.Headers.Location!.OriginalString);
        }
        await SubmitAsync("rules", new() { ["action"] = "save", ["name"] = "Demo", ["rules"] = "rule demo { condition: false }" });
        await SubmitAsync("auto", new() { ["rule"] = agent.ToString("D") });
        AngleSharp.Dom.IElement editor = await DialogAsync(admin, list + "&create=true&mode=custom");
        Assert.IsNotNull(editor.QuerySelector("textarea[name='Input.Rules']"));
        Assert.IsNull(editor.QuerySelector("table"));
        Assert.AreEqual(list, editor.QuerySelector("[data-dialog-close]")!.GetAttribute("href"));
        string runningPath = list + $"&scan={jobs[1].Id:D}";
        AngleSharp.Dom.IElement running = await DialogAsync(admin, runningPath);
        Assert.IsNull(running.QuerySelector("table"));
        AngleSharp.Dom.IElement cancel = running.QuerySelector(".scan-cancel form")!;
        Dictionary<string, string> fields = cancel.QuerySelectorAll("input[type=hidden][name]")
            .ToDictionary(field => field.GetAttribute("name")!, field => field.GetAttribute("value") ?? "");
        Assert.AreEqual($"yara-cancel-{jobs[1].Id:D}", fields["_handler"]);
        using HttpResponseMessage cancelled = await admin.PostAsync(runningPath, new FormUrlEncodedContent(fields), token);
        Assert.AreEqual(HttpStatusCode.Redirect, cancelled.StatusCode);
        Assert.IsTrue(cancelled.Headers.Location!.OriginalString.EndsWith(runningPath, StringComparison.Ordinal));
    }, context.CancellationToken);

    private sealed class ScanHandler(Func<YaraScanJob[]> jobs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            YaraScanJob[] items = jobs();
            if (request.Method == HttpMethod.Post)
            {
                if (request.RequestUri!.Segments[^1] is "rules" or "scopes")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                Assert.AreEqual($"/internal/v1/yara-scans/devices/{items[1].DeviceId:D}/{items[1].Id:D}/cancel", request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.RequestUri!.Segments[^1] == "rules")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new YaraRule(items[0].AgentId, "Test", null, "V1") }) });
            if (request.RequestUri.Segments[^2] == "rules/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new YaraRule(items[0].AgentId, "Test", null, "V1", items[0].Request.Rules)) });
            if (request.RequestUri.Segments[^1] == "scopes")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new YaraScope(items[0].Id, "/srv", null, "V1") }) });
            Guid id = Guid.Parse(request.RequestUri!.Segments[^1]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = id == items[0].DeviceId ? JsonContent.Create(items) : JsonContent.Create(items.Single(job => job.Id == id))
            });
        }
    }
    private sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, now, now, Convert.ToBase64String(new byte[8]))) });
        }
    }
    private sealed class OperationsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AuditRetentionSnapshot(365, "v1")) });
    }
}
