using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.Groups;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkspaceAggregationTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task LaterPageAbnormalDevicesAndIndependentServicesAreIncluded(bool pingFails) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid critical = Guid.CreateVersion7(); Guid host = Guid.CreateVersion7();
            Guid healthyService = Guid.CreateVersion7(); Guid waitingService = Guid.CreateVersion7(); Guid stoppedService = Guid.CreateVersion7();
            Devices devices = new(critical, host, pingFails);
            Observations observations = new(healthyService, waitingService, stoppedService);
            TaskCompletionSource agentStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Agents agents = new(agentStarted, pingFails);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Network:Url", "http://network"); builder.UseSetting("Services:HostMonitoring:Url", "http://host");
                builder.UseSetting("Services:Observability:Url", "http://observability"); builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => devices);
                    services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => new Groups());
                    services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => new Membership(healthyService, waitingService, stoppedService));
                    services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => observations);
                    services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(new Ping(critical, host, devices.SecondPageStarted, agentStarted.Task, pingFails));
                    services.RemoveAll<IAgentOverviewReader>(); services.AddSingleton<IAgentOverviewReader>(agents);
                });
            });
            using HttpClient anonymous = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/workspace/overview", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            await PingTestSite.LoginAsync(reader, "reader", token);
            using HttpResponseMessage response = await reader.GetAsync("/api/v1/workspace/overview", token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode); Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            WorkspaceOverview? result = await response.Content.ReadFromJsonAsync<WorkspaceOverview>(cancellationToken: token);
            Assert.IsNotNull(result); Assert.IsTrue(devices.ReadSecondPage);
            if (pingFails)
            {
                Assert.IsTrue(result.Ping.Unavailable);
                Assert.IsTrue(result.Agents.Unavailable);
                Assert.IsFalse(result.Services.Unavailable);
                Assert.IsTrue(agents.Cancelled);
                Assert.IsTrue(devices.CancelledThirdPage);
                return;
            }
            Assert.IsFalse(result.Ping.Unavailable); Assert.IsFalse(result.Agents.Unavailable); Assert.IsFalse(result.Services.Unavailable);
            Assert.AreEqual(12, result.Ping.Total); Assert.AreEqual(critical, result.Ping.Items[0].Id);
            Assert.HasCount(10, result.Ping.Items); Assert.DoesNotContain(x => x.Id == host, result.Ping.Items);
            Assert.AreEqual(host, Assert.ContainsSingle(result.Agents.Items).Id); Assert.AreEqual("離線", result.Agents.Items[0].State);
            Assert.AreEqual(3, result.Services.Total);
            Assert.AreEqual("正常", result.Services.Items.Single(x => x.Id == healthyService).State);
            Assert.AreEqual("尚未設定健康檢查", result.Services.Items.Single(x => x.Id == waitingService).State);
            Assert.IsNotNull(result.Services.Items.Single(x => x.Id == waitingService).LastTelemetryAt);
            Assert.IsNotNull(result.Services.Items.Single(x => x.Id == healthyService).LastTelemetryAt);
            Assert.AreEqual(1, observations.TelemetryRequests);
            Assert.IsNull(result.Services.Items.Single(x => x.Id == stoppedService).LastTelemetryAt);
            Assert.IsFalse(result.Services.Items.Single(x => x.Id == stoppedService).TelemetryUnavailable);
            Assert.AreEqual("收集已停止", result.Services.Items.Single(x => x.Id == stoppedService).State);
            Assert.AreEqual(1, result.Services.Attention);
            Assert.HasCount(2, result.Groups);
        }, context.CancellationToken);

    private sealed class Devices(Guid critical, Guid host, bool waitOnThirdPage) : HttpMessageHandler
    {
        private readonly Guid[] first = Enumerable.Range(0, 10).Select(_ => Guid.CreateVersion7()).ToArray();
        private readonly TaskCompletionSource secondPageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SecondPageStarted => secondPageStarted.Task;
        public bool ReadSecondPage { get; private set; }
        public bool CancelledThirdPage { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string query = request.RequestUri!.Query;
            if (query.Contains("page=3", StringComparison.Ordinal))
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { CancelledThirdPage = true; throw; }
                throw new InvalidOperationException("The abandoned device page returned.");
            }
            bool second = query.Contains("page=2", StringComparison.Ordinal);
            ReadSecondPage |= second;
            if (second) secondPageStarted.TrySetResult();
            Guid[] ids = second ? [critical, host] : first;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DeviceDetails[] items = ids.Select(id => new DeviceDetails(id, id == critical ? "Critical" : id == host ? "Host" : "Router", "host.example", [], id == host, true, false, now, now, Convert.ToBase64String(new byte[8]))).ToArray();
            return await Json(new DevicePage(items, second ? 2 : 1, 10, waitOnThirdPage ? 21 : 12));
        }
    }
    private sealed class Ping(Guid critical, Guid host, Task secondPageStarted, Task agentStarted, bool fail) : IPingStatusReader
    {
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) => Task.FromResult(Status(id));
        public async Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token)
        {
            if (devices.Any(device => device.Id == host))
            {
                await agentStarted.WaitAsync(TimeSpan.FromSeconds(5), token);
                if (fail) throw new HttpRequestException("Network service unavailable");
            }
            else await secondPageStarted.WaitAsync(TimeSpan.FromSeconds(5), token);
            return devices.ToDictionary(x => x.Id, x => Status(x.Id));
        }
        private DevicePingStatus Status(Guid id)
        {
            Reachability state = id == critical ? Reachability.Unreachable : id == host ? Reachability.Reachable : Reachability.Unknown;
            return new(id, [new("host.example", null, "central", state, state.ToString(), null, null, DateTimeOffset.UtcNow, false)]);
        }
    }
    private sealed class Agents(TaskCompletionSource started, bool waitForCancellation) : IAgentOverviewReader
    {
        public bool Cancelled { get; private set; }

        public async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<Guid> ids, CancellationToken token)
        {
            if (ids.Count > 0) started.TrySetResult();
            if (waitForCancellation)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { Cancelled = true; throw; }
            }
            return ids.ToDictionary(id => id, id => new AgentConnectionStatus(id, AgentConnectionState.Offline, DateTimeOffset.UtcNow, 90));
        }
    }
    private sealed class Groups : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Json(new GroupPage([new(Guid.CreateVersion7(), "A", null, 1, 0, 0, now, now, "v1"), new(Guid.CreateVersion7(), "B", null, 1, 0, 0, now, now, "v1")], 1, 50, 2));
        }
    }
    private sealed class Membership(Guid healthy, Guid waiting, Guid stopped) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Json(new GroupServicePage(
            [new(healthy, "Healthy", "prod", false), new(waiting, "Waiting", "prod", false), new(stopped, "Stopped", "prod", false)], 1, 50, 3));
    }
    private sealed class Observations(Guid healthy, Guid waiting, Guid stopped) : HttpMessageHandler
    {
        internal int TelemetryRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/internal/v1/reception/latest-by-service")
            {
                TelemetryRequests++;
                Guid[]? ids = await request.Content!.ReadFromJsonAsync<Guid[]>(cancellationToken: token);
                Assert.AreSequenceEqual(new[] { healthy, waiting, stopped }, ids, SequenceOrder.InAnyOrder);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                return await Json(new Dictionary<Guid, DateTimeOffset?> { [healthy] = now, [waiting] = now, [stopped] = null });
            }
            Assert.AreEqual("/internal/v1/public-observation/statuses", request.RequestUri.AbsolutePath);
            return await Json(new Dictionary<Guid, PublicHealthOverview>
            {
                [healthy] = new(new(ServiceHealthState.Healthy, 1, 0), null, false, false),
                [waiting] = new(new(ServiceHealthState.Unknown, 0, 0, ServiceHealthUnknownReason.NotConfigured), null, false, false),
                [stopped] = new(new(ServiceHealthState.Unknown, 0, 0), null, true, false)
            });
        }
    }
    private static Task<HttpResponseMessage> Json<T>(T value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
}
