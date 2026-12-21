using Vigiloom.Infrastructure.Clients.Platform;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LogQuotaFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanSaveAndStaleVersionConflicts() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            QuotaHandler operations = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<LogQuotaReader>().ConfigurePrimaryHttpMessageHandler(() => operations));
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/log-quota";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            page.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(2, document.QuerySelectorAll("dialog fieldset").Length);
            Assert.Contains("筆／秒", document.QuerySelector("dialog fieldset")!.TextContent);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "observability-quota");
            Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.SourceRate"] = "20"; fields["Input.SourceBurst"] = "100";
            fields["Input.GlobalRate"] = "200"; fields["Input.GlobalBurst"] = "1000";
            using (HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                using HttpResponseMessage confirmation = await admin.GetAsync(saved.Headers.Location, token);
                Assert.Contains("設定已儲存", WebUtility.HtmlDecode(await confirmation.Content.ReadAsStringAsync(token)));
                Assert.AreEqual(20, operations.Current.SourceRate);
            }
            using (HttpResponseMessage stale = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, stale.StatusCode);
                Assert.Contains("無法儲存配額", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
                Assert.AreEqual("version-2", operations.Current.Version);
            }
        }, context.CancellationToken);

    private sealed class QuotaHandler : HttpMessageHandler
    {
        public LogQuotaSettings Current { get; private set; } = new(10, 100, 100, 1000, "version-1");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/internal/v1/log-quota", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = JsonContent.Create(Current) };
            Assert.AreEqual(HttpMethod.Put, request.Method);
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            JsonElement input = body.GetProperty("settings");
            if (input.GetProperty("version").GetString() != Current.Version) return new(HttpStatusCode.Conflict);
            Current = new(input.GetProperty("sourceRate").GetInt32(), input.GetProperty("sourceBurst").GetInt32(),
                input.GetProperty("globalRate").GetInt32(), input.GetProperty("globalBurst").GetInt32(), "version-2");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Current) };
        }
    }
}
