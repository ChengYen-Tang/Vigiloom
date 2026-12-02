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
    public Task MappingRequiresConfirmationAndRejectsStaleVersion() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var collector = Guid.CreateVersion7(); var source = Guid.CreateVersion7();
            var mappings = new CollectorHandler(collector, source);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            Guid instance = Guid.CreateVersion7();
            string report = $"/settings/collector-reports?service={Guid.CreateVersion7():D}&instancePage=3#reports-heading";
            string path = $"/settings/collectors/{collector:D}/sources?instance={instance:D}&report={Uri.EscapeDataString(report)}";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using var page = await admin.GetAsync(path, token);
            var add = await HiddenFields(page, "collector-route-add", token);
            add["AddForm.SourceId"] = source.ToString("D");
            add["AddForm.Exporter"] = "otlp_http/source-b";
            using (var saved = await admin.PostAsync(path, new FormUrlEncodedContent(add), token))
            {
                string html = await saved.Content.ReadAsStringAsync(token);
                Assert.Contains("來源對應已加入", WebUtility.HtmlDecode(html));
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(html, token);
                Assert.AreEqual($"/settings/collectors/{collector:D}/instances/{instance:D}/counters?report={Uri.EscapeDataString(report)}",
                    document.QuerySelector("main > p:last-child a")?.GetAttribute("href"));
                Assert.IsTrue(mappings.Added);
            }
            using (var stale = await admin.PostAsync(path, new FormUrlEncodedContent(add), token))
                Assert.Contains("資料已變更", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
            using var mapped = await admin.GetAsync(path, token);
            var remove = await HiddenFields(mapped, "collector-route-remove", token);
            remove["RemoveForm.SourceId"] = source.ToString("D");
            using (var unconfirmed = await admin.PostAsync(path, new FormUrlEncodedContent(remove), token))
            {
                Assert.Contains("請確認移除來源對應", WebUtility.HtmlDecode(await unconfirmed.Content.ReadAsStringAsync(token)));
                Assert.IsTrue(mappings.Added);
            }
            remove[$"remove-{source:N}"] = "true";
            using (var removed = await admin.PostAsync(path, new FormUrlEncodedContent(remove), token))
            {
                Assert.Contains("來源對應已移除", WebUtility.HtmlDecode(await removed.Content.ReadAsStringAsync(token)));
                Assert.IsFalse(mappings.Added);
            }
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> HiddenFields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class SourceHandler(Guid source) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new ServiceSourceSummary(source, "Billing", DateTimeOffset.UtcNow, null, "version") }) });
    }
    private sealed class CollectorHandler(Guid collector, Guid source) : HttpMessageHandler
    {
        private int version;
        public bool Added { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var root = $"/internal/v1/collectors/{collector:D}";
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == root)
                return Json(new CollectorSummary(collector, "Collector", Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.AreEqual(root + "/routes", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json(Added ? new[] { new CollectorRouteSummary(source, "Billing", null, "otlp_http/source-b") } : []);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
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
