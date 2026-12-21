using Vigiloom.Infrastructure.Clients.Packages;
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
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            string hash = new('a', 64);
            AgentPackageView package = new(Guid.CreateVersion7(), "1.0.0", "win-x64", 10, hash) { Cached = true };
            AgentPackageView compatible = new(Guid.CreateVersion7(), "1.0.0", "win-x64-compat", 11, new string('b', 64))
                { Cached = true, InstallerCached = true };
            AgentPackageView removed = new(Guid.CreateVersion7(), "0.9.0", "win-x64", 8, hash) { Cached = false };
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Network:Url", "http://network");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host-monitoring");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteAgentPackageQuery>().ConfigurePrimaryHttpMessageHandler(() => new Handler(request =>
                        Json(request.Method == HttpMethod.Post ? (object)new[] { package }
                            : request.RequestUri!.Query == "?page=2" ? new AgentPackagePage([], 2, false)
                            : new AgentPackagePage([compatible, package, removed], 1, true))));
                    services.AddHttpClient<RemoteAgentReleases>().ConfigurePrimaryHttpMessageHandler(() => new Handler(_ => Json(new AgentReleasePage(
                        [new AgentRelease("1.0.0", true, null, [new("win-x64", 10, hash), new("linux-x64", 10, hash)])], 1, true))));
                    services.AddHttpClient<RemoteAgentPackageLibrary>().ConfigurePrimaryHttpMessageHandler(() => new DownloadHandler());
                    services.AddHttpClient<Vigiloom.Infrastructure.Clients.Resources.RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(
                        () => new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                });
            });
            using HttpClient client = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(client, "admin", token);
            using HttpResponseMessage management = await client.GetAsync("/settings/agent-packages", token);
            management.EnsureSuccessStatusCode();
            IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await management.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector("main a[href='/devices/agent-install']"));
            IElement retainedVersion = document.QuerySelectorAll("section[aria-labelledby='catalog-title'] li")
                .Single(row => row.TextContent.Contains(removed.Version, StringComparison.Ordinal));
            Assert.Contains("未下載", retainedVersion.TextContent);
            Assert.IsNull(retainedVersion.QuerySelector("button"));
            IHtmlDocument install = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync("/devices/agent-install", token), token);
            Assert.IsNotNull(install.QuerySelector("main a[href='/devices']"));
            Assert.IsNotNull(install.QuerySelector("main a[href='/settings/agent-packages']"));
            Assert.IsNotNull(install.QuerySelector("form[action='/api/v1/agent-installers/1.0.0/win-x64']"));
            IHtmlDocument legacy = await new HtmlParser().ParseDocumentAsync(
                await client.GetStringAsync("/devices/agent-install?platform=Windows&architecture=x64&edition=compat&version=1.0.0", token), token);
            Assert.IsNotNull(legacy.QuerySelector("a[href='/api/v1/agent-installers/1.0.0/win-x64-compat']"));
            Assert.IsNull(legacy.QuerySelector("select[name='architecture'] option[value='compat']"));
            Assert.Contains("舊版 CPU 相容版", legacy.Body!.TextContent);
            Assert.IsNull(install.QuerySelector($"select[name='package'] option[value='{removed.Id:D}']"));
            string? next = install.QuerySelector("nav a[href='/devices/agent-install?page=2']")!.GetAttribute("href");
            IHtmlDocument empty = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(next, token), token);
            Assert.Contains("本頁沒有已下載的版本。", empty.Body!.TextContent);
            Assert.IsNotNull(empty.QuerySelector("nav a[href='/devices/agent-install?page=1']"));
            IElement sync = document.QuerySelector("section[aria-labelledby='catalog-title'] a[href*='releases=']")!;
            Uri documentBase = new(management.RequestMessage!.RequestUri!, document.QuerySelector("base")!.GetAttribute("href")!);
            Uri destination = new(documentBase, sync.GetAttribute("href")!);
            Assert.AreEqual("/settings/agent-packages?releases=1", destination.PathAndQuery);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (HttpResponseMessage english = await client.GetAsync(destination, token))
            {
                english.EnsureSuccessStatusCode();
                string text = (await new HtmlParser().ParseDocumentAsync(await english.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("Agent package library", text);
                Assert.Contains("Sync releases", text);
                Assert.DoesNotContain("Remove cached package", text);
                Assert.Contains("win-x64", text);
            }
            using (HttpResponseMessage catalog = await client.GetAsync("/settings/agent-packages", token))
            {
                catalog.EnsureSuccessStatusCode();
                IHtmlDocument library = await new HtmlParser().ParseDocumentAsync(await catalog.Content.ReadAsStringAsync(token), token);
                Assert.Contains("Package versions", library.Body!.TextContent);
                Assert.Contains("Remove cached package", library.Body.TextContent);
                Assert.Contains("Not downloaded", library.Body.TextContent);
                Assert.IsNotNull(library.QuerySelector("nav a[href='/settings/agent-packages?page=2']"));
            }
            client.DefaultRequestHeaders.AcceptLanguage.Clear();
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using (HttpResponseMessage simplified = await client.GetAsync("/settings/agent-packages?releases=1", token))
            {
                string text = (await new HtmlParser().ParseDocumentAsync(await simplified.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("Agent 软件包库", text);
            }
            client.DefaultRequestHeaders.AcceptLanguage.Clear();
            using HttpResponseMessage response = await client.GetAsync("/settings/agent-packages?releases=1", token);
            response.EnsureSuccessStatusCode();
            IHtmlDocument html = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.Contains(" · 預覽版", html.Body!.TextContent);
            Assert.Contains("已下載", html.Body.TextContent);
            Assert.IsNull(html.QuerySelector("form[action*='/download?'] input[value='win-x64']"));
            Assert.IsNotNull(html.QuerySelector("section[aria-labelledby='release-list'] a[href='/settings/agent-packages?releases=2']"));
            Assert.IsNull(html.QuerySelector("[aria-labelledby='catalog-title']"));
            IElement? form = html.QuerySelectorAll("form[action='/settings/agent-packages/download?releases=1']")
                .SingleOrDefault(item => item.QuerySelector("input[name='runtimeIdentifier']")?.GetAttribute("value") == "linux-x64");
            Assert.IsNotNull(form);
            Assert.AreEqual("linux-x64", form.QuerySelector("input[name='runtimeIdentifier']")!.GetAttribute("value"));
            Dictionary<string, string> fields = form.QuerySelectorAll("input[name]").ToDictionary(input => input.GetAttribute("name")!, input => input.GetAttribute("value") ?? "");
            using FormUrlEncodedContent content = new(fields);
            using HttpResponseMessage download = await client.PostAsync(form.GetAttribute("action"), content, token);
            Assert.AreEqual(HttpStatusCode.Redirect, download.StatusCode);
            Assert.AreEqual("/settings/agent-packages?releases=1&download=unavailable", download.Headers.Location?.OriginalString);
            Guid device = Guid.CreateVersion7();
            Guid group = Guid.CreateVersion7();
            string grouped = $"/settings/agent-packages?page=2&releases=3&device={device:D}&group={group:D}";
            IHtmlDocument scoped = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(grouped, token), token);
            Assert.IsNotNull(scoped.QuerySelector($"dialog[data-workspace-dialog] a[href='/devices/{device:D}/agent-version?group={group:D}']"));
            Assert.IsNull(scoped.QuerySelector("dialog .overlay"));
            Assert.IsNull(scoped.QuerySelector("dialog [aria-labelledby='catalog-title']"));
            Assert.IsNotNull(scoped.QuerySelector($"dialog a[href='/settings/agent-packages?page=2&device={device:D}&group={group:D}']"));
            Assert.IsNotNull(scoped.QuerySelector($"nav a[href='/settings/agent-packages?page=2&releases=2&device={device:D}&group={group:D}']"));
            IElement scopedDownload = scoped.QuerySelectorAll("form[action*='/download?']")
                .Single(item => item.QuerySelector("input[name='runtimeIdentifier']")?.GetAttribute("value") == "linux-x64");
            using FormUrlEncodedContent values = new(scopedDownload.QuerySelectorAll("input[name]").Select(input =>
                new KeyValuePair<string, string>(input.GetAttribute("name")!, input.GetAttribute("value") ?? "")));
            using HttpResponseMessage scopedResult = await client.PostAsync(scopedDownload.GetAttribute("action"), values, token);
            Assert.AreEqual(grouped + "&download=unavailable", scopedResult.Headers.Location?.OriginalString);
            const string filters = "&listSearch=lab&listFilter=Unreachable&listPage=2";
            IHtmlDocument rollback = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(grouped + "&rollback=true" + filters, token), token);
            Assert.AreEqual($"/devices/{device:D}/agent-version?group={group:D}&rollback=true{filters}",
                rollback.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            Assert.IsNotNull(rollback.QuerySelector($"dialog a[href='/settings/agent-packages?page=2&device={device:D}&group={group:D}&rollback=true{filters}']"));
            IHtmlDocument fromHost = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(grouped + "&from=host" + filters, token), token);
            Assert.AreEqual($"/devices/{device:D}?tab=agent&group={group:D}{filters}",
                fromHost.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            IHtmlDocument untrusted = await new HtmlParser().ParseDocumentAsync(await client.GetStringAsync(
                $"/settings/agent-packages?device={device:D}&list=https%3A%2F%2Fexample.invalid&returnUrl=https%3A%2F%2Fexample.invalid", token), token);
            Assert.IsNotNull(untrusted.QuerySelector($"dialog[data-workspace-dialog] a[href='/devices/{device:D}/agent-version']"));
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
            System.Text.Json.JsonElement body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
            Assert.AreEqual("1.0.0", body.GetProperty("version").GetString());
            Assert.AreEqual("linux-x64", body.GetProperty("runtimeIdentifier").GetString());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
