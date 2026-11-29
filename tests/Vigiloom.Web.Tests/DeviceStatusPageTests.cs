using System.Net;
using System.Net.Http.Json;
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
public sealed class DeviceStatusPageTests(TestContext context)
{
    [TestMethod]
    public Task DevicePageShowsPingAndAgentStatesIndependently() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var id = Guid.CreateVersion7();
            var statuses = new Statuses();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(statuses);
                    services.RemoveAll<IAgentStatusReader>(); services.AddSingleton<IAgentStatusReader>(statuses);
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceResponse(id));
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new NotFound());
                });
            });
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            async Task<(string Ping, string Agent)> ReadAsync()
            {
                using var response = await reader.GetAsync($"/devices/{id:D}", token);
                response.EnsureSuccessStatusCode();
                var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                string Field(string name) => document.QuerySelectorAll("dl.device-details div")
                    .First(row => row.QuerySelector("dt")?.TextContent.Trim() == name).QuerySelector("dd")!.TextContent.Trim();
                return (Field("Ping 狀態"), Field("Agent 狀態"));
            }
            Assert.AreEqual(("可達", "已失聯"), await ReadAsync());
            using (var response = await reader.GetAsync($"/devices/{id:D}", token))
            {
                var body = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                Assert.Contains("25.5%", body);
                Assert.Contains("4,096 位元組", body);
                Assert.DoesNotContain("編輯設備", body); Assert.DoesNotContain("確認封存", body);
            }
            statuses.Online = true;
            Assert.AreEqual(("不可達", "已連線"), await ReadAsync());
        }, context.CancellationToken);

    private sealed class Statuses : IPingStatusReader, IAgentStatusReader
    {
        public bool Online { get; set; }
        public Task<AgentConnectionStatus?> GetAsync(Guid deviceId, CancellationToken token) => Task.FromResult<AgentConnectionStatus?>(
            new(deviceId, Online ? AgentConnectionState.Online : AgentConnectionState.Offline, DateTimeOffset.UtcNow, 90,
                Process: new(25.5, 4096, DateTimeOffset.UtcNow)));
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string deviceVersion, CancellationToken token) => Task.FromResult(
            new DevicePingStatus(id, [new(targets[0], null, "central", Online ? Reachability.Unreachable : Reachability.Reachable,
                Online ? "不可達" : "可達", Online ? PingOutcome.Timeout : PingOutcome.Success, null, DateTimeOffset.UtcNow, false)]));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token) =>
            throw new NotSupportedException();
    }
    private sealed class DeviceResponse(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "version")) });
    }
    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
