using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CollectorSourceFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorManagesMappingsAndStaleVersionsAreRejected() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid collector = Guid.CreateVersion7(); Guid source = Guid.CreateVersion7();
            CollectorHandler mappings = new(collector, source);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<CollectorManagement>().ConfigurePrimaryHttpMessageHandler(() => mappings);
                    services.AddHttpClient<SourceManagement>().ConfigurePrimaryHttpMessageHandler(() => new SourceHandler(source));
                });
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string firstPath = $"/settings/collector?collectorId={collector:D}&settingsSearch=Collector";
            using HttpResponseMessage first = await admin.GetAsync(firstPath, token);
            first.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument firstPage = await new HtmlParser().ParseDocumentAsync(await first.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(firstPage.QuerySelector($"option[value='{source:D}']"));
            Assert.IsNotNull(firstPage.QuerySelector($"a[href$='{firstPath}&page=2']"));
            const string directory = "/settings/collector?page=2&settingsSearch=Collector";
            using HttpResponseMessage directoryPage = await admin.GetAsync(directory, token);
            directoryPage.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument listing = await new HtmlParser().ParseDocumentAsync(await directoryPage.Content.ReadAsStringAsync(token), token);
            string? next = listing.QuerySelector("a[href*='collectorPage=2']")?.GetAttribute("href");
            Assert.AreEqual(directory + "&collectorPage=2", next);
            using HttpResponseMessage second = await admin.GetAsync(next, token);
            second.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument nextPage = await new HtmlParser().ParseDocumentAsync(await second.Content.ReadAsStringAsync(token), token);
            Assert.Contains("Billing", nextPage.Body!.TextContent);
            Assert.IsNotNull(nextPage.QuerySelector($"a[href='{directory}']"));
            string path = $"/settings/collector?collectorId={collector:D}&page=2&settingsSearch=Collector&collectorPage=2";
            Assert.IsNotNull(nextPage.QuerySelector($"a[href='{path}']"));
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            string markup = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(token));
            Assert.Contains(path + "&issue=true", markup);
            using HttpResponseMessage issue = await admin.GetAsync(path + "&issue=true", token);
            AngleSharp.Html.Dom.IHtmlDocument createPage = await new HtmlParser().ParseDocumentAsync(await issue.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(path, createPage.QuerySelector("[data-dialog-close]")!.GetAttribute("href"));
            Assert.Contains("Billing", markup);
            Assert.DoesNotContain("Revoked source", markup);
            Assert.Contains(directory + "&collectorPage=2", markup);
            Dictionary<string, string> add = await HiddenFields(page, "save-collector-route", token);
            add["Mapping.Source"] = source.ToString("D");
            add["Mapping.Exporter"] = "otlp_http/source-b";
            using (HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(add), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                Assert.AreEqual(path, new Uri(admin.BaseAddress!, saved.Headers.Location!).PathAndQuery);
            }
            Assert.IsTrue(mappings.Added);
            using (HttpResponseMessage stale = await admin.PostAsync(path, new FormUrlEncodedContent(add), token))
                Assert.Contains("無法更新來源對應", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
            using HttpResponseMessage mapped = await admin.GetAsync(path, token);
            Dictionary<string, string> remove = await HiddenFields(mapped, $"collector-remove-{source:D}", token);
            using (HttpResponseMessage removed = await admin.PostAsync(path, new FormUrlEncodedContent(remove), token))
                Assert.AreEqual(HttpStatusCode.Redirect, removed.StatusCode);
            Assert.IsFalse(mappings.Added);
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> HiddenFields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class SourceHandler(Guid source) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSourceSummary[] page = request.RequestUri!.Query == "?page=2"
                ? [new(source, "Billing", now, null, "version"), new(Guid.CreateVersion7(), "Revoked source", now, now, "version")]
                : Enumerable.Range(1, 50).Select(index => new ServiceSourceSummary(Guid.CreateVersion7(), $"Service {index}", now, null, "version")).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) });
        }
    }
    private sealed class CollectorHandler(Guid collector, Guid source) : HttpMessageHandler
    {
        private int version;
        public bool Added { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string root = $"/internal/v1/collectors/{collector:D}";
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/internal/v1/collectors")
            {
                CollectorSummary[] items = request.RequestUri.Query == "?page=2"
                    ? [new(collector, "Collector", Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, "0")]
                    : Enumerable.Range(1, 50).Select(index => new CollectorSummary(Guid.CreateVersion7(), $"Collector {index}",
                        Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, "0")).ToArray();
                return Json(items);
            }
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == root)
                return Json(new CollectorSummary(collector, "Collector", Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.AreEqual(root + "/routes", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json(Added ? new[] { new CollectorRouteSummary(source, "Billing", null, "otlp_http/source-b") } : []);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreEqual(source, body.GetProperty("sourceId").GetGuid());
            if (body.GetProperty("version").GetString() != version.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Json(CollectorChangeStatus.Conflict);
            Added = body.GetProperty("add").GetBoolean();
            if (Added) Assert.AreEqual("otlp_http/source-b", body.GetProperty("exporter").GetString());
            version++;
            return Json(CollectorChangeStatus.Updated);
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
