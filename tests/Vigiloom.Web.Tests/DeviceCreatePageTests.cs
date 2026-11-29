using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DeviceCreatePageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorMustConfirmArchiveAndRestoreStaysDisabled() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var devices = new Devices();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1"); builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => devices);
                    services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(new Ping());
                });
            });
            using var admin = PingTestSite.Client(web); await PingTestSite.LoginAsync(admin, "admin", token);
            var path = $"/devices/{devices.Id:D}";
            async Task<Dictionary<string, string>> Fields(HttpResponseMessage response)
            {
                response.EnsureSuccessStatusCode();
                var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "device-archive");
                return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            }
            using var page = await admin.GetAsync(path, token);
            var fields = await Fields(page);
            using (var denied = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                Assert.Contains("請先確認操作影響", WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync(token)));
            Assert.IsFalse(devices.Archived);
            fields["Action.Confirm"] = "true";
            using (var archived = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token)) Assert.AreEqual(HttpStatusCode.Redirect, archived.StatusCode);
            Assert.IsTrue(devices.Archived);
            using var archivedPage = await admin.GetAsync(path, token);
            var restore = await Fields(archivedPage); restore["Action.Confirm"] = "true";
            using (var restored = await admin.PostAsync(path, new FormUrlEncodedContent(restore), token)) Assert.AreEqual(HttpStatusCode.Redirect, restored.StatusCode);
            Assert.IsFalse(devices.Archived); Assert.IsFalse(devices.Enabled);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorCanCreateAndInvalidInputIsPreserved() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var devices = new Devices();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => devices));
            });
            using var reader = PingTestSite.Client(web); using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token); await PingTestSite.LoginAsync(admin, "admin", token);
            using (var denied = await reader.GetAsync("/devices/new", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using var page = await admin.GetAsync("/devices/new", token);
            var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "device-edit");
            var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.Name"] = "Test router"; fields["Input.Address"] = "https://invalid.example";
            fields["Input.DeepMonitoring"] = "false"; fields["Input.Enabled"] = "true";
            using (var invalid = await admin.PostAsync("/devices/new", new FormUrlEncodedContent(fields), token))
            {
                var result = await new HtmlParser().ParseDocumentAsync(await invalid.Content.ReadAsStringAsync(token), token);
                Assert.Contains("請輸入有效的 IPv4、IPv6 或 DNS 名稱", result.Body!.TextContent);
                Assert.AreEqual("Test router", result.QuerySelector("#device-name")!.GetAttribute("value"));
                Assert.AreEqual("https://invalid.example", result.QuerySelector("#device-address")!.GetAttribute("value"));
            }
            fields["Input.Address"] = "example.com";
            using var created = await admin.PostAsync("/devices/new", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, created.StatusCode); Assert.IsTrue(devices.Created);
            Assert.Contains($"/devices/{devices.Id:D}", created.Headers.Location?.OriginalString ?? "");
        }, context.CancellationToken);

    private sealed class Devices : HttpMessageHandler
    {
        public Guid Id { get; } = Guid.CreateVersion7();
        public bool Created { get; private set; }
        public bool Archived { get; private set; }
        public bool Enabled { get; private set; } = true;
        private int version = 1;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var readAt = DateTimeOffset.UtcNow;
                return Json(new DeviceDetails(Id, "Test router", "example.com", [], false, Enabled, Archived, readAt, readAt, $"v{version}"));
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/address-matches", StringComparison.Ordinal)) return Json(Array.Empty<DeviceDetails>());
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            if (request.RequestUri.AbsolutePath.EndsWith("/archive", StringComparison.Ordinal))
            {
                Assert.AreEqual($"v{version}", body.GetProperty("version").GetString());
                Archived = body.GetProperty("archive").GetBoolean(); Enabled = false; version++;
                var changedAt = DateTimeOffset.UtcNow;
                return Json(new DeviceResult(DeviceResultStatus.Success, new(Id, "Test router", "example.com", [], false, Enabled, Archived, changedAt, changedAt, $"v{version}")));
            }
            var input = body.GetProperty("input");
            var address = input.GetProperty("address").GetString();
            if (address == "https://invalid.example") return Json(new DeviceResult(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]>
                { ["address"] = ["請輸入有效的 IPv4、IPv6 或 DNS 名稱。"] }));
            Assert.AreEqual("example.com", address); Created = true; var now = DateTimeOffset.UtcNow;
            return Json(new DeviceResult(DeviceResultStatus.Success, new(Id, "Test router", address!, [], false, true, false, now, now, "v1")));
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
    private sealed class Ping : IPingStatusReader
    {
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) => Task.FromResult(new DevicePingStatus(id, []));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DevicePingStatus>>(new Dictionary<Guid, DevicePingStatus>());
    }
}
