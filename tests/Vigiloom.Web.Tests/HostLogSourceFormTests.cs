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
using Vigiloom.Web.Devices;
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
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var id = Guid.CreateVersion7();
            var host = new HostHandler(id);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(id));
                    services.AddHttpClient<RemoteHostLogSettings>().ConfigurePrimaryHttpMessageHandler(() => host);
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            var path = $"/devices/{id:D}/log-sources";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            string addPath = path + "?add=true";
            using HttpResponseMessage response = await admin.GetAsync(addPath, token);
            response.EnsureSuccessStatusCode();
            var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "host-log-source");
            var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.Name"] = "Application log";
            fields["Input.Kind"] = "TextFile";
            fields["Input.Target"] = "/var/log/application.log";
            fields["Input.TextMode"] = "SingleLine";
            fields["Input.Enabled"] = "true";
            using HttpResponseMessage created = await admin.PostAsync(addPath, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, created.StatusCode);
            Assert.IsTrue(host.Created);
            var editPath = $"{path}/{host.SourceId:D}";
            using var editPage = await admin.GetAsync(editPath, token);
            editPage.EnsureSuccessStatusCode();
            var editDocument = await new HtmlParser().ParseDocumentAsync(await editPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement editForm = editDocument.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "host-log-source");
            var editFields = editForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            editFields["Input.Name"] = "Updated log";
            editFields["Input.TextMode"] = "SingleLine";
            editFields["Input.Enabled"] = "true";
            using var updated = await admin.PostAsync(editPath, new FormUrlEncodedContent(editFields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, updated.StatusCode,
                (await new HtmlParser().ParseDocumentAsync(await updated.Content.ReadAsStringAsync(token), token))
                    .QuerySelector("[aria-labelledby=log-source]")?.TextContent);
            Assert.IsTrue(host.Updated);
        }, context.CancellationToken);

    private sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }
    private sealed class HostHandler(Guid device) : HttpMessageHandler
    {
        public bool Created { get; private set; }
        public bool Updated { get; private set; }
        public Guid SourceId { get; } = Guid.CreateVersion7();
        private readonly Guid generation = Guid.CreateVersion7();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/log-sources", request.RequestUri!.AbsolutePath);
                HostLogSourceView[] items = Created ? [new(new(SourceId, generation, AgentLogSourceKind.TextFile, "Application log", "/var/log/application.log", true, 1, AgentTextLogMode.SingleLine), "version")] : [];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(items) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            var input = body.GetProperty("input");
            if (request.RequestUri!.AbsolutePath.EndsWith("/update", StringComparison.Ordinal))
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/log-sources/{SourceId:D}/update", request.RequestUri.AbsolutePath);
                Assert.AreEqual("Updated log", input.GetProperty("name").GetString());
                Assert.AreEqual("version", input.GetProperty("version").GetString());
                Updated = true;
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
