using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CustomBaselineFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanRecordBaselineExceptionAndReaderCannot() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid source = Guid.CreateVersion7(); Guid revision = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7();
            Security security = new(source, revision, device);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => security);
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(device));
                });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            string path = $"/devices/{device:D}?tab=security&baselineException=true";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                denied.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument content = await new HtmlParser().ParseDocumentAsync(await denied.Content.ReadAsStringAsync(token), token);
                Assert.IsNull(content.QuerySelector("input[value='record-baseline-exception']"));
            }
            using HttpResponseMessage exceptionPage = await admin.GetAsync(path, token);
            Dictionary<string, string> fields = await Fields(exceptionPage, "record-baseline-exception", token);
            fields["Note.Source"] = $"{BaselineSources.LocalPrefix}{source:D}";
            fields["Note.Reason"] = "Temporary exception";
            using HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.AreEqual($"/devices/{device:D}?tab=security", new Uri(admin.BaseAddress!, saved.Headers.Location!).PathAndQuery);
            Assert.IsTrue(security.ExceptionRecorded);
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> Fields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8])))
            });
    }
    private sealed class Security(Guid source, Guid revision, Guid device) : HttpMessageHandler
    {
        public bool ExceptionRecorded { get; private set; }
        private readonly BaselineCheck check = new("draft", "SSH permissions", "linux", ["ubuntu:24.04"], BaselineSources.LinuxShadowOperation,
            "/etc/ssh/sshd_config", "0600", "", "管理員自訂");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == $"/internal/v1/devices/{device:D}/baseline-exceptions")
            {
                JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
                Assert.AreEqual("Temporary exception", body.GetProperty("input").GetProperty("reason").GetString());
                ExceptionRecorded = true;
                return Json(BaselineExceptionStatus.Recorded);
            }
            if (path != $"/internal/v1/devices/{device:D}/baseline") return new(HttpStatusCode.NotFound);
            return Json(new DeviceBaselineView(device, null, 3600,
                [new($"{BaselineSources.LocalPrefix}{source:D}", "check", check.Title, BaselineSourceAvailability.Ready, null, null, check, source, revision)]));
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
