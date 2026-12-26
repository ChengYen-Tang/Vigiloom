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
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DeviceStatusPageTests(TestContext context)
{
    [TestMethod]
    public Task DevicePageShowsPingAndAgentStatesIndependently() =>
        IdentityCases.ExecuteAsync(async (identity, token) =>
        {
            Guid id = Guid.CreateVersion7();
            Statuses statuses = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                    services.AddHttpClient(nameof(RemoteHostMetrics)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Get));
                });
            });
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            async Task<(string Ping, string Agent)> ReadAsync()
            {
                using HttpResponseMessage response = await reader.GetAsync($"/devices/{id:D}", token);
                response.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                string[] badges = document.QuerySelectorAll(".workstation-heading .badge").Select(item => item.TextContent.Trim()).ToArray();
                Assert.HasCount(2, badges);
                return (badges[0], badges[1]);
            }
            Assert.AreEqual(("Ping · 可達", "Agent · 心跳中斷"), await ReadAsync());
            using (HttpResponseMessage response = await reader.GetAsync($"/devices/{id:D}", token))
            {
                string body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                Assert.DoesNotContain("編輯設備", body); Assert.DoesNotContain("確認封存", body);
            }
            statuses.Online = true;
            Assert.AreEqual(("Ping · 離線", "Agent · 心跳正常"), await ReadAsync());
            statuses.NetworkUnavailable = true;
            Assert.AreEqual(("Ping · 無資料", "Agent · 心跳正常"), await ReadAsync());
        }, context.CancellationToken);

    private sealed class Statuses : IPingStatusReader, IAgentStatusReader
    {
        public bool Online { get; set; }
        public bool NetworkUnavailable { get; set; }
        public Task<AgentConnectionStatus?> GetAsync(Guid deviceId, CancellationToken token) => Task.FromResult<AgentConnectionStatus?>(
            new(deviceId, Online ? AgentConnectionState.Online : AgentConnectionState.Offline, DateTimeOffset.UtcNow, 90,
                Process: new(25.5, 4096, DateTimeOffset.UtcNow)));
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string deviceVersion, CancellationToken token) => Task.FromResult(
            new DevicePingStatus(id, [new(targets[0], null, "central", Online ? Reachability.Unreachable : Reachability.Reachable,
                Online ? "不可達" : "可達", Online ? PingOutcome.Timeout : PingOutcome.Success, null, DateTimeOffset.UtcNow, false)]));
        public async Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token)
        {
            if (NetworkUnavailable) throw new HttpRequestException("Network service is unavailable.");
            PingDeviceSnapshot snapshot = Assert.ContainsSingle(devices);
            DevicePingStatus status = await GetStatusAsync(snapshot.Id, snapshot.Targets, Convert.ToBase64String(snapshot.Version), token);
            return new Dictionary<Guid, DevicePingStatus> { [snapshot.Id] = status };
        }
    }
    private sealed class DeviceResponse(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }
    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
