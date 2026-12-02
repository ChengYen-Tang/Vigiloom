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
public sealed class CollectorReportsPageTests(TestContext context)
{
    [TestMethod]
    public Task CountersDistinguishSameNameSourcesAndExplainFailures() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var collector = Guid.CreateVersion7(); var instance = Guid.CreateVersion7();
            var source = Guid.CreateVersion7(); var other = Guid.CreateVersion7();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<CollectorManagement>()
                    .ConfigurePrimaryHttpMessageHandler(() => new Counters(collector, instance, source, other)));
            });
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            string report = $"/settings/collector-reports?service={Guid.CreateVersion7():D}&servicePage=3&instancePage=2&collectorPage=4#reports-heading";
            string counterPath = $"/settings/collectors/{collector:D}/instances/{instance:D}/counters";
            using HttpResponseMessage response = await admin.GetAsync($"{counterPath}?source={source:D}&report={Uri.EscapeDataString(report)}", token);
            response.EnsureSuccessStatusCode();
            string html = await response.Content.ReadAsStringAsync(token);
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(html, token);
            Assert.AreEqual(report, document.QuerySelector("main > p:last-child a")?.GetAttribute("href"));
            Assert.AreEqual($"{counterPath}?source={other:D}&report={Uri.EscapeDataString(report)}",
                document.QuerySelectorAll(".source-identities a")[1].GetAttribute("href"));
            string body = WebUtility.HtmlDecode(html);
            Assert.Contains(source.ToString("D"), body);
            Assert.Contains(other.ToString("D"), body);
            Assert.Contains("otlp_http/source-a", body);
            Assert.Contains("otlp_http/source-b", body);
            Assert.Contains("比較期間失敗計數增加", body);
            Assert.Contains("送出失敗可能隨後重試", body);
            Assert.Contains("Log 已送出", body);
            Assert.Contains("12345", body);
        }, context.CancellationToken);

    [TestMethod]
    public Task SelectsAndRegistersTheIntendedService() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var selected = Guid.CreateVersion7(); var other = Guid.CreateVersion7(); var source = Guid.CreateVersion7();
            var collector = new CollectorHandler(selected, source);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteApplicationManagement>().ConfigurePrimaryHttpMessageHandler(() => new Applications(selected, other, source));
                    services.AddHttpClient<CollectorManagement>().ConfigurePrimaryHttpMessageHandler(() => collector);
                });
            });
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            var path = $"/settings/collector-reports?service={selected:D}";
            using var response = await admin.GetAsync(path, token);
            response.EnsureSuccessStatusCode();
            var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector($"input[name='service'][value='{selected:D}']"));
            Assert.IsNotNull(document.QuerySelector($"input[name='service'][value='{other:D}']"));
            Assert.Contains("collector-node-a", document.Body!.TextContent);
            var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "collector-register");
            var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Registration.Name"] = "Primary collector";
            fields["Registration.Confirm"] = "true";
            using var registered = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.Contains("Collector 已登記", WebUtility.HtmlDecode(await registered.Content.ReadAsStringAsync(token)));
            Assert.IsTrue(collector.Registered);
        }, context.CancellationToken);

    private sealed class Applications(Guid selected, Guid other, Guid source) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[]
            {
                new ManagedServiceSummary(selected, "Collector", "prod", source, null, "v1"),
                new ManagedServiceSummary(other, "Collector", "prod", Guid.CreateVersion7(), null, "v1")
            }) });
    }
    private sealed class Counters(Guid collector, Guid instance, Guid source, Guid other) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var root = $"/internal/v1/collectors/{collector:D}";
            object result = request.RequestUri!.AbsolutePath switch
            {
                var path when path == root => new CollectorSummary(collector, "Collector", Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, "v1"),
                var path when path == root + "/routes" => new[]
                {
                    new CollectorRouteSummary(source, "Same name", null, "otlp_http/source-a"),
                    new CollectorRouteSummary(other, "Same name", null, "otlp_http/source-b")
                },
                var path when path == $"{root}/sources/{source:D}/instances/{instance:D}/counters" =>
                    new CollectorCounterPage("otlp_http/source-a", "collector-node-a", DateTimeOffset.UtcNow, null, null, null, null,
                        [new("otelcol_exporter_sent_log_records", "series-a", "12345", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)],
                        [new("otelcol_exporter_send_failed_log_records", FailureObservation.Increased, null, null)], false),
                _ => throw new InvalidOperationException("Unexpected Collector request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
    private sealed class CollectorHandler(Guid service, Guid source) : HttpMessageHandler
    {
        public bool Registered { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                Assert.AreEqual(service, body.GetProperty("serviceId").GetGuid());
                Assert.AreEqual("Primary collector", body.GetProperty("name").GetString());
                Assert.IsTrue(body.GetProperty("dedicatedSourceConfirmed").GetBoolean());
                Registered = true;
                return Json(new CollectorChangeResult(CollectorChangeStatus.Updated, Guid.CreateVersion7()));
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/collectors", StringComparison.Ordinal))
                return Json(Array.Empty<CollectorSummary>());
            Assert.AreEqual($"/internal/v1/collectors/observations/{service:D}", request.RequestUri.AbsolutePath);
            return Json(new CollectorObservationPage(service, source, null, null, DateTimeOffset.UtcNow,
                [new(Guid.CreateVersion7(), "collector-node-a", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)], null, false));
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
