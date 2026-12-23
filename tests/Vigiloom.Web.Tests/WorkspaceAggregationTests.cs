using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkspaceAggregationTests(TestContext context)
{
    [TestMethod]
    [TestCategory("Browser")]
    [DoNotParallelize]
    public Task ServiceComparison_LiveUpdatesKeepTheReadersChoiceUntilNavigation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid healthy = Guid.CreateVersion7(), waiting = Guid.CreateVersion7(), stopped = Guid.CreateVersion7();
            Observations observations = new(healthy, waiting, stopped);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => new Groups());
                    services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => new Membership(healthy, waiting, stopped));
                    services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => observations);
                });
            });
            web.UseKestrel(0);
            web.StartServer();
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            IPage page = await browser.NewPageAsync();
            await page.GotoAsync(new Uri(web.ClientOptions.BaseAddress, "/account/login?ReturnUrl=%2Fservices").AbsoluteUri);
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.RunAndWaitForResponseAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync(),
                response => response.Url.EndsWith("/workspace/changes", StringComparison.Ordinal) && response.Ok, new() { Timeout = 12000 });

            ChangeSignals signals = web.Services.GetRequiredService<ChangeSignals>();
            ILocator summary = page.Locator(".comparison-panel summary");
            ILocator comparison = page.Locator(".comparison-panel .comparison");
            await Assertions.Expect(comparison).ToBeHiddenAsync();
            await summary.ClickAsync();
            await Assertions.Expect(comparison).ToBeVisibleAsync();
            observations.Latency = 315;
            signals.Mark(ChangeArea.Resources);
            await Assertions.Expect(comparison).ToContainTextAsync("315 ms", new() { Timeout = 10000 });
            await Assertions.Expect(comparison).ToBeVisibleAsync();

            await summary.ClickAsync();
            observations.Latency = 425;
            signals.Mark(ChangeArea.Resources);
            await Assertions.Expect(comparison).ToContainTextAsync("425 ms", new() { Timeout = 10000 });
            await Assertions.Expect(comparison).ToBeHiddenAsync();
            await summary.ClickAsync();
            await page.GetByRole(AriaRole.Main).GetByRole(AriaRole.Link, new() { Name = "應用服務", Exact = true }).ClickAsync();
            await Assertions.Expect(comparison).ToBeHiddenAsync();
        }, context.CancellationToken);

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
            Assert.AreEqual(52, result.Ping.Total); Assert.AreEqual(critical, result.Ping.Items[0].Id);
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

            int reads = devices.Reads;
            string offline = await reader.GetStringAsync("/devices?status=Unreachable", token);
            Assert.Contains(critical.ToString("D"), offline);
            Assert.DoesNotContain(host.ToString("D"), offline);
            Assert.AreEqual(2, devices.Reads - reads, "The page and counts must share the two inventory reads.");
            string later = await reader.GetStringAsync("/devices?page=2", token);
            Assert.Contains(critical.ToString("D"), later);
            Assert.Contains(host.ToString("D"), later);
            Assert.DoesNotContain("Router", later);

            devices.FailSecondOverviewPage = true;
            string recovered = await reader.GetStringAsync("/devices?status=Unreachable", token);
            Assert.Contains(critical.ToString("D"), recovered, "Discard an incomplete overview and read the directory.");
            Assert.DoesNotContain(host.ToString("D"), recovered);

            int statuses = observations.StatusRequests;
            string inactive = await reader.GetStringAsync("/services?health=Inactive", token);
            Assert.Contains(stoppedService.ToString("D"), inactive);
            Assert.DoesNotContain(waitingService.ToString("D"), inactive);
            Assert.AreEqual(1, observations.StatusRequests - statuses);
            Assert.AreEqual(1, observations.TelemetryRequests, "The list does not need the dashboard's most recent telemetry.");
        }, context.CancellationToken);

    private sealed class Devices(Guid critical, Guid host, bool waitOnThirdPage) : HttpMessageHandler
    {
        private readonly Guid[] first = Enumerable.Range(0, 50).Select(_ => Guid.CreateVersion7()).ToArray();
        public bool FailSecondOverviewPage { get; set; }
        private readonly TaskCompletionSource secondPageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SecondPageStarted => secondPageStarted.Task;
        public bool ReadSecondPage { get; private set; }
        private int reads;
        public int Reads => reads;
        public bool CancelledThirdPage { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref reads);
            string query = request.RequestUri!.Query;
            if (query.Contains("page=3", StringComparison.Ordinal))
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { CancelledThirdPage = true; throw; }
                throw new InvalidOperationException("The abandoned device page returned.");
            }
            bool second = query.Contains("page=2", StringComparison.Ordinal);
            if (second && FailSecondOverviewPage && query.Contains("summary=true", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            ReadSecondPage |= second;
            if (second) secondPageStarted.TrySetResult();
            Guid[] ids = second ? [critical, host] : first;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DeviceDetails[] items = ids.Select(id => new DeviceDetails(id, id == critical ? "Critical" : id == host ? "Host" : "Router", "host.example", [], id == host, true, false, now, now, Convert.ToBase64String(new byte[8]))).ToArray();
            return await Json(new DevicePage(items, second ? 2 : 1, first.Length, waitOnThirdPage ? 101 : 52));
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
            if (request.RequestUri!.AbsolutePath.EndsWith("/device/options", StringComparison.Ordinal))
                return Json(Array.Empty<DeviceGroupOption>());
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
        internal int Latency { get; set; } = 150;
        internal int TelemetryRequests { get; private set; }
        internal int StatusRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/internal/v1/application-list/summary")
            {
                Guid[]? ids = await request.Content!.ReadFromJsonAsync<Guid[]>(cancellationToken: token);
                if (ids is { Length: > 1 })
                    return await Json(new Dictionary<Guid, ApplicationListSummary>
                    {
                        [healthy] = new(new(new(ServiceHealthState.Healthy, 1, 0), null, false), 1, 1, 0, Latency)
                    });
                Assert.AreEqual(stopped, Assert.ContainsSingle(ids!));
                return await Json(new Dictionary<Guid, ApplicationListSummary>
                {
                    [stopped] = new(new(new(ServiceHealthState.Unknown, 0, 0), null, true), 0, null, null, null)
                });
            }
            if (request.RequestUri.AbsolutePath == "/internal/v1/public-observation/statuses") StatusRequests++;
            if (request.RequestUri.AbsolutePath == "/internal/v1/reception/latest-by-service")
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
                [healthy] = new(new(ServiceHealthState.Healthy, 1, 0), null, false),
                [waiting] = new(new(ServiceHealthState.Unknown, 0, 0, ServiceHealthUnknownReason.NotConfigured), null, false),
                [stopped] = new(new(ServiceHealthState.Unknown, 0, 0), null, true)
            });
        }
    }
    private static Task<HttpResponseMessage> Json<T>(T value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
}
