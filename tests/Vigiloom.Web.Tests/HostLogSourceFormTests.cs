using Vigiloom.Infrastructure.Clients.Packages;
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.AgentVersions;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogSourceFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanCreateLogSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid id = Guid.CreateVersion7();
            HostHandler host = new(id);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IAgentStatusReader>(host);
                    services.AddSingleton<IDeviceInventoryAgent>(host);
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(id));
                    services.AddHttpClient<RemoteHostLogSettings>().ConfigurePrimaryHttpMessageHandler(() => host);
                });
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string path = $"/devices/{id:D}/log-sources";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            string addPath = path + "?add=true";
            using HttpResponseMessage response = await admin.GetAsync(addPath, token);
            response.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(document.QuerySelector(".native-logs"));
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "host-log-source");
            Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.Name"] = "Application log";
            fields["Input.Kind"] = "TextFile";
            fields["Input.Target"] = "/var/log/application.log";
            fields["Input.TextMode"] = "SingleLine";
            fields["Input.Enabled"] = "true";
            using HttpResponseMessage created = await admin.PostAsync(addPath, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, created.StatusCode);
            Assert.IsTrue(host.Created);
            const string filters = "level=Error&logPage=2&search=OpenSSH%2FOperational";
            using HttpResponseMessage list = await admin.GetAsync($"{path}?{filters}", token);
            list.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument sourceList = await new HtmlParser().ParseDocumentAsync(await list.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(sourceList.QuerySelector(".native-logs"));
            Assert.AreEqual($"/devices/{id:D}?tab=logs&{filters}", sourceList.QuerySelector(".workspace-dialog-close")?.GetAttribute("href"));
            AngleSharp.Dom.IElement source = sourceList.QuerySelector("dialog .log-source-row")!;
            Assert.AreEqual("Application log", source.QuerySelector("strong")!.TextContent);
            Assert.Contains("/var/log/application.log", source.QuerySelector("small")!.TextContent);
            string editPath = $"{path}/{host.SourceId:D}?{filters}";
            Assert.AreEqual(editPath, source.QuerySelector("a")?.GetAttribute("href"));
            using HttpResponseMessage editPage = await admin.GetAsync(editPath, token);
            editPage.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument editDocument = await new HtmlParser().ParseDocumentAsync(await editPage.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(editDocument.QuerySelector(".native-logs, dialog [role=dialog], dialog .log-source-row"));
            Assert.AreEqual($"{path}?{filters}", editDocument.QuerySelector("dialog [data-dialog-close]")!.GetAttribute("href"));
            AngleSharp.Dom.IElement editForm = editDocument.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "host-log-source");
            Dictionary<string, string>? editFields = editForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            editFields["Input.Name"] = "Updated log";
            editFields["Input.TextMode"] = "SingleLine";
            editFields["Input.Enabled"] = "true";
            using HttpResponseMessage updated = await admin.PostAsync(editPath, new FormUrlEncodedContent(editFields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, updated.StatusCode,
                (await new HtmlParser().ParseDocumentAsync(await updated.Content.ReadAsStringAsync(token), token))
                    .QuerySelector("[aria-labelledby=log-source]")?.TextContent);
            Assert.IsTrue(host.Updated);
            Assert.EndsWith($"{path}?{filters}", updated.Headers.Location?.OriginalString ?? "");
            string logs = $"/devices/{id:D}?tab=logs";
            using HttpResponseMessage browse = await admin.GetAsync(logs, token);
            browse.EnsureSuccessStatusCode();
            document = await new HtmlParser().ParseDocumentAsync(await browse.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement toggle = document.QuerySelector("#log-toggle")!;
            Assert.IsNotNull(toggle);
            Dictionary<string, string> post = toggle.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            post["toggle"] = document.QuerySelector($"button[form=log-toggle][value$='{host.SourceId:D}']")!.GetAttribute("value")!;
            using HttpResponseMessage switched = await admin.PostAsync(logs, new FormUrlEncodedContent(post), token);
            Assert.AreEqual(HttpStatusCode.Redirect, switched.StatusCode);
            Assert.IsTrue(host.Disabled);
            Assert.IsNotNull(document.QuerySelector("button[value='+ForwardedEvents']"));
            Assert.IsNotNull(document.QuerySelector("#available-channels option[value='OpenSSH/Operational']"));
            post["toggle"] = "+";
            post["channelName"] = "OpenSSH/Operational";
            using HttpResponseMessage enabled = await admin.PostAsync(logs, new FormUrlEncodedContent(post), token);
            Assert.AreEqual(HttpStatusCode.Redirect, enabled.StatusCode);
            Assert.IsTrue(host.ChannelAdded);
            string readerLogs = await reader.GetStringAsync(logs, token);
            Assert.DoesNotContain("OpenSSH/Operational", readerLogs);
            Assert.DoesNotContain("id=\"log-toggle\"", readerLogs);
        }, context.CancellationToken);

    private sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }
    private sealed class HostHandler(Guid device) : HttpMessageHandler, IAgentStatusReader, IDeviceInventoryAgent
    {
        private readonly Guid agent = Guid.CreateVersion7();
        public bool ChannelAdded { get; private set; }
        public Task<(bool Exists, Guid? AgentId)> ResolveAsync(Guid deviceId, CancellationToken token) =>
            Task.FromResult<(bool, Guid?)>((deviceId == device, agent));
        public Task<AgentConnectionStatus?> GetAsync(Guid deviceId, CancellationToken token) =>
            Task.FromResult<AgentConnectionStatus?>(new(deviceId, AgentConnectionState.Online, DateTimeOffset.UtcNow, 60,
                Process: new(null, null, DateTimeOffset.UtcNow, RuntimeIdentifier: "win-x64")));
        public bool Created { get; private set; }
        public bool Disabled { get; private set; }
        public bool Updated { get; private set; }
        public Guid SourceId { get; } = Guid.CreateVersion7();
        private readonly Guid generation = Guid.CreateVersion7();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.AbsolutePath == $"/internal/v1/devices/{device:D}/log-sources/channels/{agent:D}")
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { "ForwardedEvents", "OpenSSH/Operational" }) };
                Assert.AreEqual($"/internal/v1/devices/{device:D}/log-sources", request.RequestUri!.AbsolutePath);
                HostLogSourceView[] items = Created ? [new(new(SourceId, generation, AgentLogSourceKind.TextFile, "Application log", "/var/log/application.log", true, 1, AgentTextLogMode.SingleLine), "version")] : [];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(items) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            JsonElement input = body.GetProperty("input");
            if (request.RequestUri!.AbsolutePath.EndsWith("/update", StringComparison.Ordinal))
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/log-sources/{SourceId:D}/update", request.RequestUri.AbsolutePath);
                if (Updated)
                {
                    Assert.AreEqual("Application log", input.GetProperty("name").GetString());
                    Disabled = !input.GetProperty("enabled").GetBoolean();
                }
                else Assert.AreEqual("Updated log", input.GetProperty("name").GetString());
                Assert.AreEqual("version", input.GetProperty("version").GetString());
                Updated = true;
            }
            else if (input.GetProperty("target").GetString() == "OpenSSH/Operational")
            {
                ChannelAdded = input.GetProperty("enabled").GetBoolean();
            }
            else
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/log-sources", request.RequestUri.AbsolutePath);
                Assert.AreEqual("Application log", input.GetProperty("name").GetString());
                Assert.AreEqual("/var/log/application.log", input.GetProperty("target").GetString());
                Created = true;
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HostLogConfigurationResult(HostLogConfigurationStatus.Success)) };
        }
    }
}
