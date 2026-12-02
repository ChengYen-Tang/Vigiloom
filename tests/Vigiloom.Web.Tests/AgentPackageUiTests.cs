using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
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
            AgentPackageView removed = new(Guid.CreateVersion7(), "0.9.0", "win-x64", 8, hash) { Cached = false };
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteAgentPackageQuery>().ConfigurePrimaryHttpMessageHandler(() => new Handler(request =>
                        Json(request.Method == HttpMethod.Post ? (object)new[] { package }
                            : request.RequestUri!.Query == "?page=2" ? new AgentPackagePage([], 2, false)
                            : new AgentPackagePage([package, removed], 1, true))));
                    services.AddHttpClient<RemoteAgentReleases>().ConfigurePrimaryHttpMessageHandler(() => new Handler(_ => Json(new AgentReleasePage(
                        [new AgentRelease("1.0.0", true, null, [new("win-x64", 10, hash), new("linux-x64", 10, hash)])], 1, true))));
                    services.AddHttpClient<RemoteAgentPackageLibrary>().ConfigurePrimaryHttpMessageHandler(() => new DownloadHandler());
                });
            });
            using var client = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(client, "admin", token);
            using var management = await client.GetAsync("/settings/agent-packages", token);
            management.EnsureSuccessStatusCode();
            var document = await new HtmlParser().ParseDocumentAsync(await management.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector("main header a[href='/devices/agent-install']"));
            IElement retainedVersion = document.QuerySelectorAll("section[aria-labelledby='catalog-title'] tbody tr")
                .Single(row => row.QuerySelector("td")?.TextContent == removed.Version);
            Assert.Contains("未下載", retainedVersion.TextContent);
            Assert.IsNull(retainedVersion.QuerySelector("button"));
            var install = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync("/devices/agent-install", token), token);
            Assert.IsNotNull(install.QuerySelector("a[href='/devices?sort=created&descending=true']"));
            Assert.IsNotNull(install.QuerySelector("main header a[href='/settings/agent-packages']"));
            var next = install.QuerySelector("nav a[href='/devices/agent-install?page=2']")!.GetAttribute("href");
            var empty = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(next, token), token);
            Assert.Contains("本頁沒有已下載的版本。", empty.Body!.TextContent);
            Assert.IsNotNull(empty.QuerySelector("nav a[href='/devices/agent-install?page=1']"));
            var sync = document.QuerySelector("section[aria-labelledby='release-title'] a")!;
            var documentBase = new Uri(management.RequestMessage!.RequestUri!, document.QuerySelector("base")!.GetAttribute("href")!);
            var destination = new Uri(documentBase, sync.GetAttribute("href")!);
            Assert.AreEqual("/settings/agent-packages?releases=1", destination.PathAndQuery);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (var english = await client.GetAsync(destination, token))
            {
                english.EnsureSuccessStatusCode();
                var text = (await new HtmlParser().ParseDocumentAsync(await english.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("Agent package management", text);
                Assert.Contains("Platform package catalog", text);
                Assert.Contains("Remove file", text);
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
            Assert.AreEqual("/settings/agent-packages?releases=2", html.QuerySelectorAll("section[aria-labelledby='release-title'] a")[1].GetAttribute("href"));
            Assert.AreEqual("/settings/agent-packages?page=2&releases=1", html.QuerySelector("section[aria-labelledby='catalog-title'] nav a")!.GetAttribute("href"));
            IElement? form = html.QuerySelector("form[action='/settings/agent-packages/download?releases=1']");
            Assert.IsNotNull(form);
            Assert.AreEqual("linux-x64", form.QuerySelector("input[name='runtimeIdentifier']")!.GetAttribute("value"));
            var fields = form.QuerySelectorAll("input[name]").ToDictionary(input => input.GetAttribute("name")!, input => input.GetAttribute("value") ?? "");
            using var download = await client.PostAsync(form.GetAttribute("action"), new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, download.StatusCode);
            Assert.AreEqual("/settings/agent-packages?releases=1&download=unavailable", download.Headers.Location?.OriginalString);
            Guid device = Guid.CreateVersion7();
            Guid group = Guid.CreateVersion7();
            string grouped = $"/settings/agent-packages?page=2&releases=3&device={device:D}&group={group:D}";
            IHtmlDocument scoped = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(grouped, token), token);
            Assert.IsNotNull(scoped.QuerySelector($"main header a[href='/devices/{device:D}/agent-version?group={group:D}']"));
            Assert.Contains("本頁沒有套件版本。", scoped.Body!.TextContent);
            Assert.IsNotNull(scoped.QuerySelector($"nav a[href='/settings/agent-packages?page=1&releases=3&device={device:D}&group={group:D}']"));
            IElement scopedDownload = scoped.QuerySelector("form[action*='/download?']")!;
            using FormUrlEncodedContent values = new(scopedDownload.QuerySelectorAll("input[name]").Select(input =>
                new KeyValuePair<string, string>(input.GetAttribute("name")!, input.GetAttribute("value") ?? "")));
            using HttpResponseMessage scopedResult = await client.PostAsync(scopedDownload.GetAttribute("action"), values, token);
            Assert.AreEqual(grouped + "&download=unavailable", scopedResult.Headers.Location?.OriginalString);
            IHtmlDocument untrusted = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(
                $"/settings/agent-packages?device={device:D}&list=https%3A%2F%2Fexample.invalid&returnUrl=https%3A%2F%2Fexample.invalid", token), token);
            Assert.IsNotNull(untrusted.QuerySelector($"main header a[href='/devices/{device:D}/agent-version']"));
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
