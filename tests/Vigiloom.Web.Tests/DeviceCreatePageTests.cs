using Vigiloom.Infrastructure.Clients.Applications;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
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
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Devices devices = new();
            using WebApplicationFactory<Program> site = Site(identity.Address, devices);
            using HttpClient administrator = PingTestSite.Client(site);
            await PingTestSite.LoginAsync(administrator, "admin", token);
            string path = $"/devices/{devices.Id:D}?action=archive";
            using HttpResponseMessage page = await administrator.GetAsync(path, token);
            Dictionary<string, string> fields = await FieldsAsync(page, "device-lifecycle", token);
            using HttpResponseMessage unconfirmed = await administrator.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.Contains("請先確認操作影響", WebUtility.HtmlDecode(await unconfirmed.Content.ReadAsStringAsync(token)));
            Assert.IsFalse(devices.Archived);

            fields["confirm"] = "yes";
            using HttpResponseMessage archived = await administrator.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, archived.StatusCode);
            Assert.IsTrue(devices.Archived);

            const string archive = "/devices/archived?search=Test&page=2&settingsSearch=devices";
            IHtmlDocument list = await new HtmlParser().ParseDocumentAsync(await administrator.GetStringAsync(archive, token), token);
            Assert.IsNotNull(list.QuerySelector("main a[href='/settings?search=devices']"));
            string detail = list.QuerySelector(".resource-name a")!.GetAttribute("href")!;
            IHtmlDocument workspace = await new HtmlParser().ParseDocumentAsync(await administrator.GetStringAsync(detail, token), token);
            Assert.IsNotNull(workspace.QuerySelector($"main a[href='{archive}']"));
            string restorePath = detail + "&action=restore";
            using HttpResponseMessage archivedPage = await administrator.GetAsync(restorePath, token);
            Dictionary<string, string> restore = await FieldsAsync(archivedPage, "device-lifecycle", token);
            restore["confirm"] = "yes";
            using HttpResponseMessage restored = await administrator.PostAsync(restorePath, new FormUrlEncodedContent(restore), token);
            Assert.AreEqual(HttpStatusCode.Redirect, restored.StatusCode);
            Assert.AreEqual(archive, new Uri(administrator.BaseAddress!, restored.Headers.Location!).PathAndQuery);
            Assert.IsFalse(devices.Archived);
            Assert.IsFalse(devices.Enabled);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorCanCreateWithGroupAndInvalidInputIsPreserved() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Devices devices = new();
            using WebApplicationFactory<Program> site = Site(identity.Address, devices);
            using HttpClient reader = PingTestSite.Client(site);
            using HttpClient administrator = PingTestSite.Client(site);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(administrator, "admin", token);
            const string path = "/devices?form=new";
            using HttpResponseMessage readerPage = await reader.GetAsync(path, token);
            Assert.DoesNotContain("device-form-title", await readerPage.Content.ReadAsStringAsync(token));
            using HttpResponseMessage edit = await administrator.GetAsync(path, token);
            Dictionary<string, string> fields = await FieldsAsync(edit, "device-form", token);
            fields["Input.Name"] = "Test router";
            fields["Input.Target"] = "https://invalid.example";
            fields["Input.Enabled"] = "true";
            fields["Input.Selected"] = devices.Group.ToString("D");
            using HttpResponseMessage invalid = await administrator.PostAsync(path, new FormUrlEncodedContent(fields), token);
            IHtmlDocument invalidPage = await new HtmlParser().ParseDocumentAsync(await invalid.Content.ReadAsStringAsync(token), token);
            Assert.Contains("請輸入有效的 IPv4、IPv6 或 DNS 名稱", invalidPage.Body!.TextContent);
            Assert.AreEqual("Test router", invalidPage.QuerySelector("#device-name")!.GetAttribute("value"));
            Assert.AreEqual("https://invalid.example", invalidPage.QuerySelector("#device-address")!.GetAttribute("value"));
            fields["Input.Target"] = "example.com";
            using HttpResponseMessage created = await administrator.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, created.StatusCode);
            Assert.IsTrue(devices.Created);
            Assert.AreEqual(new Uri(administrator.BaseAddress!, "/devices"), new Uri(administrator.BaseAddress!, created.Headers.Location!));
        }, context.CancellationToken);

    [TestMethod]
    public Task AgentEditorSubmitsSelectedInterfacesAndKeepsManualAddress() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Devices devices = new() { HasAgent = true };
            using WebApplicationFactory<Program> site = Site(identity.Address, devices);
            using HttpClient admin = PingTestSite.Client(site);
            await PingTestSite.LoginAsync(admin, "admin", token);
            string path = $"/devices?form={devices.Id:D}";
            using HttpResponseMessage edit = await admin.GetAsync(path, token);
            Dictionary<string, string> fields = await FieldsAsync(edit, "device-form", token);
            string html = WebUtility.HtmlDecode(await edit.Content.ReadAsStringAsync(token));
            Assert.Contains("00:11:22:33:44:55", html);
            Assert.DoesNotContain("fe80::1%4", html);
            fields["Input.Name"] = "Test router";
            fields["Input.Target"] = "example.com";
            fields["Input.Enabled"] = "true";
            fields["Input.TargetMode"] = "adapters";
            using HttpResponseMessage missing = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.Contains("請選擇至少一張網路介面卡", WebUtility.HtmlDecode(await missing.Content.ReadAsStringAsync(token)));
            Assert.IsNull(devices.Saved);
            fields["Input.AdapterIds"] = "eth0";
            fields["Input.IncludeIPv6"] = "true";
            using HttpResponseMessage response = await admin.PostAsync(path, new FormUrlEncodedContent(
                [.. fields, new("Input.AdapterIds", "eth1")]), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            Assert.IsNotNull(devices.Saved?.Follow);
            Assert.AreSequenceEqual(new[] { "eth0", "eth1" }, devices.Saved.Follow.AdapterIds);
            Assert.IsTrue(devices.Saved.Follow.IncludeIPv6);
            Assert.AreEqual("example.com", devices.Saved.Address);
            fields["Input.TargetMode"] = "manual";
            using HttpResponseMessage manual = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, manual.StatusCode);
            Assert.IsEmpty(devices.Saved.Follow!.AdapterIds);
            Assert.IsFalse(devices.Saved.Follow.IncludeIPv6);
        }, context.CancellationToken);

    private static WebApplicationFactory<Program> Site(string identity, Devices devices) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Observability:Url", "http://127.0.0.1:1");
            builder.UseSetting("Logging:LogLevel:Microsoft", "Warning");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<RemotePublicationManagement>().ConfigurePrimaryHttpMessageHandler(() => devices);
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => devices);
                services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => new Groups(devices.Group));
                services.RemoveAll<IPingStatusReader>();
                services.AddSingleton<IPingStatusReader, Ping>();
            });
        });

    private static async Task<Dictionary<string, string>> FieldsAsync(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(item => item.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(item => item.GetAttribute("name")!, item => item.GetAttribute("value") ?? "");
    }

    private sealed class Devices : HttpMessageHandler
    {
        public Guid Id { get; } = Guid.CreateVersion7();
        public Guid Group { get; } = Guid.CreateVersion7();
        public bool HasAgent { get; init; }
        public DeviceInput? Saved { get; private set; }
        public bool Created { get; private set; }
        public bool Archived { get; private set; }
        public bool Enabled { get; private set; } = true;
        private int version = 1;
        private string Version => Convert.ToBase64String(BitConverter.GetBytes((long)version));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DeviceDetails Read() => new(Id, "Test router", "example.com", [], HasAgent, Enabled, Archived, now, now, Version)
            {
                Adapters = HasAgent ? [new("eth0", "LAN", "00:11:22:33:44:55", ["192.0.2.1", "fe80::1%4"]),
                    new("eth1", "VPN", null, [])] : []
            };
            if (path.Contains("/publication-management/", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Put)
            {
                Saved = (await request.Content!.ReadFromJsonAsync<DeviceWriteRequest>(cancellationToken: token))!.Input;
                return Json(new DeviceResult(DeviceResultStatus.Success, Read()));
            }
            if (request.Method == HttpMethod.Get)
                return path.EndsWith($"/{Id:D}", StringComparison.Ordinal) ? Json(Read())
                    : Archived ? Json(new DevicePage([Read()], 2, 50, 51)) : Json(new DevicePage([], 1, 50, 0));
            if (path.EndsWith("/address-matches", StringComparison.Ordinal)) return Json(Array.Empty<DeviceDetails>());
            Assert.AreEqual(HttpMethod.Post, request.Method);
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            if (path.EndsWith("/archive", StringComparison.Ordinal))
            {
                Assert.AreEqual(Version, body.GetProperty("version").GetString());
                Archived = body.GetProperty("archive").GetBoolean();
                Enabled = false;
                version++;
                return Json(new DeviceResult(DeviceResultStatus.Success, Read()));
            }
            JsonElement input = body.GetProperty("input");
            string? address = input.GetProperty("address").GetString();
            if (address == "https://invalid.example")
                return Json(new DeviceResult(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]>
                    { ["address"] = ["請輸入有效的 IPv4、IPv6 或 DNS 名稱。"] }));
            Assert.AreEqual("example.com", address);
            Assert.AreEqual(Group, input.GetProperty("groupEdits").GetProperty("add")[0].GetGuid());
            Created = true;
            return Json(new DeviceResult(DeviceResultStatus.Success, Read()));
        }
    }

    private sealed class Groups(Guid group) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/options", StringComparison.Ordinal)
                ? Json(new[] { new DeviceGroupOption(group, "Test group", false) })
                : Json(new GroupPage([], 1, 50, 0)));
    }

    private sealed class Ping : IPingStatusReader
    {
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) =>
            Task.FromResult(new DevicePingStatus(id, []));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DevicePingStatus>>(new Dictionary<Guid, DevicePingStatus>());
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
}
