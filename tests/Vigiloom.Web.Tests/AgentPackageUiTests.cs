using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.AgentPackages;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AgentPackageUiTests(TestContext context)
{
    [TestMethod]
    public Task ReleasePageShowsCachedPlatformsAndHandlesUnavailableDownload() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var hash = new string('a', 64);
            var package = new AgentPackageView(Guid.CreateVersion7(), "1.0.0", "win-x64", 10, hash) { Cached = true };
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteAgentPackageQuery>().ConfigurePrimaryHttpMessageHandler(() => new Handler(request =>
                        Json(request.Method == HttpMethod.Post ? (object)new[] { package } : new AgentPackagePage([package], 1, false))));
                    services.AddHttpClient<RemoteAgentReleases>().ConfigurePrimaryHttpMessageHandler(() => new Handler(_ => Json(new AgentReleasePage(
                        [new AgentRelease("1.0.0", true, null, [new("win-x64", 10, hash), new("linux-x64", 10, hash)])], 1, false))));
                    services.AddHttpClient<RemoteAgentPackageLibrary>().ConfigurePrimaryHttpMessageHandler(() => new DownloadHandler());
                });
            });
            using var client = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(client, "admin", token);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (var english = await client.GetAsync("/settings/agent-packages?releases=1", token))
            {
                english.EnsureSuccessStatusCode();
                var text = (await new HtmlParser().ParseDocumentAsync(await english.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("Agent package management", text);
                Assert.Contains("Downloaded", text);
                Assert.Contains("win-x64", text);
            }
            client.DefaultRequestHeaders.AcceptLanguage.Clear();
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using (var simplified = await client.GetAsync("/settings/agent-packages?releases=1", token))
            {
                var text = (await new HtmlParser().ParseDocumentAsync(await simplified.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("Agent 软件包管理", text);
            }
            client.DefaultRequestHeaders.AcceptLanguage.Clear();
            using var response = await client.GetAsync("/settings/agent-packages?releases=1", token);
            response.EnsureSuccessStatusCode();
            var html = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.Contains("Preview", html.Body!.TextContent);
            var form = html.QuerySelector("form[action='/settings/agent-packages/download']");
            Assert.IsNotNull(form);
            Assert.AreEqual("linux-x64", form.QuerySelector("input[name='runtimeIdentifier']")!.GetAttribute("value"));
            var fields = form.QuerySelectorAll("input[name]").ToDictionary(input => input.GetAttribute("name")!, input => input.GetAttribute("value") ?? "");
            using var download = await client.PostAsync(form.GetAttribute("action"), new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, download.StatusCode);
            Assert.AreEqual("/settings/agent-packages?releases=1&download=unavailable", download.Headers.Location?.OriginalString);
        }, context.CancellationToken);

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request));
    }
    private sealed class DownloadHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/internal/v1/agent-packages/download", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
            Assert.AreEqual("1.0.0", body.GetProperty("version").GetString());
            Assert.AreEqual("linux-x64", body.GetProperty("runtimeIdentifier").GetString());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
