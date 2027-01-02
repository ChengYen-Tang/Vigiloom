extern alias ResourcesHost;
extern alias NetworkHost;
extern alias HostMonitoring;
extern alias ObservabilityHost;
using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.HostMonitoring;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Services;
using ObservabilityHost::Vigiloom.Observability.Application.Health;
using Vigiloom.Web.Publishing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Events;
using Vigiloom.Web.HostMonitoring;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using NetworkHost::Vigiloom.Network.Domain;
using NetworkHost::Vigiloom.Network.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Application;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ObservabilityHost::Vigiloom.Observability.Domain;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkspaceOverviewTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OverviewUsesHostServiceForAgentStatus(bool suppliesBinding) => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        OnlineAgentStatus? reader = new();
        Guid hostId = Guid.CreateVersion7();
        OverviewHistory events = new(hostId);
        OverviewGroups groups = new();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Network:Url", "http://network");
            builder.UseSetting("Services:Operations:Url", "http://operations");
            builder.UseSetting("Services:HostMonitoring:Url", "http://host-monitoring");
            builder.UseSetting("Services:Observability:Url", "http://observability");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAgentOverviewReader>();
                services.AddSingleton<IAgentOverviewReader>(reader);
                services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(new OverviewPing());
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new OverviewDevice(hostId, suppliesBinding));
                services.AddHttpClient<Vigiloom.Infrastructure.Clients.Packages.RemoteAgentPackageLibrary>().ConfigurePrimaryHttpMessageHandler(() => new RecentHosts(hostId));
                services.AddHttpClient<RemoteAgentStatus>().ConfigurePrimaryHttpMessageHandler(() => new RecentHosts(hostId));
                services.AddHttpClient<RemoteHostMetrics>().ConfigurePrimaryHttpMessageHandler(() => events);
                services.AddHttpClient<RemoteResourceNames>().ConfigurePrimaryHttpMessageHandler(() => new RecentHosts(hostId));
                services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => groups);
                services.AddHttpClient<RemoteNotificationReader>().ConfigurePrimaryHttpMessageHandler(() => events);
                services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => events);
                services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => events);
            });
        });
        using HttpClient client = PingTestSite.Client(factory);
        await PingTestSite.LoginAsync(client, "reader", token);
        WorkspaceOverview? overview = await client.GetFromJsonAsync<WorkspaceOverview>("/api/v1/workspace/overview", token);
        Assert.IsNotNull(overview);
        Assert.HasCount(10, overview.Groups);
        Assert.AreEqual("連線中", overview.Agents.Items.Single(x => x.Id == hostId).State);
        Assert.AreEqual(1, overview.Agents.Healthy);
        Assert.AreEqual(1, overview.Ping.Healthy);
        Assert.AreEqual(suppliesBinding, reader.ReceivedBinding);
        if (!suppliesBinding)
        {
            string legacy = WebUtility.HtmlDecode(await client.GetStringAsync("/", token));
            Assert.Contains("暫時無法取得主機效能", legacy);
            Assert.DoesNotContain("78%", legacy);
        }
        else
        {
            int pages = groups.Pages;
            string dashboard = WebUtility.HtmlDecode(await client.GetStringAsync("/", token));
            Assert.Contains("Monitor-125", dashboard);
            Assert.AreEqual(pages, groups.Pages);
            Assert.AreEqual(1, groups.Options);
            WorkspaceOverview? summary = await client.GetFromJsonAsync<WorkspaceOverview>("/api/v1/workspace/overview?includeGroups=false", token);
            Assert.IsNotNull(summary);
            Assert.IsEmpty(summary.Groups);
            Assert.AreEqual(pages, groups.Pages);
            Assert.DoesNotContain("Agent · 連線中", dashboard);
            Assert.DoesNotContain("Ping · 可達", dashboard);
            Assert.Contains("尚無事件", dashboard);
            Assert.Contains("服務穩定性", dashboard);
            Assert.Contains("7m 0s", dashboard);
            Assert.Contains("78%", dashboard);
            Assert.DoesNotContain("outside.metrics", dashboard);
            Assert.IsNull(summary.Insights);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            reader.History = new(now.AddHours(-3), now.AddMinutes(-5), now.AddMinutes(-1), null);
            events.Rows = [new(hostId, now.AddMinutes(-2), MonitoringChangeKind.PingRecovered, "router.example"),
                new(events.Service, now.AddMinutes(-8), MonitoringChangeKind.ServiceUnhealthy),
                new(Guid.CreateVersion7(), now.AddSeconds(-1), MonitoringChangeKind.PingOffline, "outside.scope")];
            string changed = WebUtility.HtmlDecode(await client.GetStringAsync("/", token));
            Assert.Contains("Agent · 已恢復", changed);
            Assert.Contains("Ping · 已恢復", changed);
            Assert.Contains("Agent · 心跳中斷", changed);
            Assert.IsLessThan(changed.IndexOf("Ping · 已恢復", StringComparison.Ordinal), changed.IndexOf("Agent · 已恢復", StringComparison.Ordinal));
            Assert.IsLessThan(changed.IndexOf("Agent · 心跳中斷", StringComparison.Ordinal), changed.IndexOf("Ping · 已恢復", StringComparison.Ordinal));
            Assert.DoesNotContain("服務 · 異常", changed);
            Assert.DoesNotContain("outside.scope", changed);
            Assert.DoesNotContain("Agent · 首次上線", changed);
            Assert.DoesNotContain("card alert heading", changed);
            reader.History = new(now.AddHours(-3), null, null, null);
            string hour = WebUtility.HtmlDecode(await client.GetStringAsync("/?hours=1", token));
            Assert.DoesNotContain("Agent · 首次上線", hour);
            Assert.Contains("healthHours=1#checks", hour);
            Assert.Contains("minutes=60", hour);
            Assert.Contains("服務 · 異常", hour);
            Assert.Contains("Agent · 首次上線", WebUtility.HtmlDecode(await client.GetStringAsync("/", token)));
            reader.LastBeforeOutage = now.AddMinutes(-6);
            WorkspaceOverview? interrupted = await client.GetFromJsonAsync<WorkspaceOverview>("/api/v1/workspace/overview", token);
            Assert.IsNotNull(interrupted);
            Assert.AreEqual(now.AddMinutes(-6).AddSeconds(90), interrupted.Agents.RecentChanges.First().At);
            Assert.AreEqual(MonitoringChangeKind.AgentInterrupted, interrupted.Agents.RecentChanges.First().Kind);
            events.Fail = true;
            string partial = WebUtility.HtmlDecode(await client.GetStringAsync("/", token));
            Assert.Contains("部分變化紀錄暫時無法取得", partial);
            Assert.Contains("暫時無法取得主機效能", partial);
            Assert.Contains("服務穩定性", partial);
            Assert.Contains("card alert heading", partial);
            Assert.Contains("Agent · 心跳中斷", partial);
            using HttpClient admin = PingTestSite.Client(factory);
            await PingTestSite.LoginAsync(admin, "admin", token);
            string recent = WebUtility.HtmlDecode(await admin.GetStringAsync("/devices/agent-install?view=status", token));
            Assert.Contains("0.1.0-preview.10", recent);
            Assert.Contains("Recent heartbeat host", recent);
            Assert.Contains("異常模組數", recent);
            Assert.Contains($"/devices/{hostId:D}?tab=agent", recent);
        }
        reader.Fail = true;
        WorkspaceOverview? unavailable = await client.GetFromJsonAsync<WorkspaceOverview>("/api/v1/workspace/overview", token);
        Assert.IsNotNull(unavailable);
        Assert.IsTrue(unavailable.Agents.Unavailable);
        Assert.IsNull(unavailable.Agents.Healthy);
        Assert.IsFalse(unavailable.Ping.Unavailable);
    }, context.CancellationToken);

    private sealed class OverviewHistory(Guid hostId) : HttpMessageHandler
    {
        public Guid Service { get; } = Guid.CreateVersion7();
        public MonitoringChange[] Rows { get; set; } = [];
        public bool Fail { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            JsonContent? content = request.RequestUri!.AbsolutePath switch
            {
                string path when path.EndsWith("/services", StringComparison.Ordinal) =>
                    JsonContent.Create(new GroupServiceOverviewPage([new(Service, "API", "prod", true)], 1, 50, false)),
                "/internal/v1/public-observation/statuses" => JsonContent.Create(new Dictionary<Guid, PublicHealthOverview>
                    { [Service] = new(new(ServiceHealthState.Healthy, 1, 0, ServiceHealthUnknownReason.None), DateTimeOffset.UtcNow, false) }),
                "/internal/v1/history/ping-changes" when !Fail => JsonContent.Create(Rows.Where(x => x.Id != Service).ToArray()),
                "/internal/v1/host-metrics/overview" when !Fail => JsonContent.Create(new HostLoad[]
                {
                    new(hostId, 78, DateTimeOffset.UtcNow, null, null, null, null, null, null),
                    new(Guid.CreateVersion7(), 100, DateTimeOffset.UtcNow, null, null, null, null, null, null, "outside.metrics")
                }),
                "/internal/v1/health/overview" => JsonContent.Create(new ServiceSummary(Rows.Where(x => x.Id == Service).ToArray(),
                    [new(Service, [ServiceHealthState.Unhealthy], TimeSpan.FromMinutes(7), TimeSpan.FromHours(1))])),
                _ => null
            };
            return Task.FromResult(content is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class OverviewGroups : HttpMessageHandler
    {
        private readonly GroupDetails[] rows = Enumerable.Range(1, 125).Select(index =>
            new GroupDetails(Guid.CreateVersion7(), $"Monitor-{index:D3}", null, 1, 0, 0,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "1")).ToArray();
        public int Pages;
        public int Options;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/device/options", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Options);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(rows.Select(row => new DeviceGroupOption(row.Id, row.Name, false)).ToArray()) });
            }
            Interlocked.Increment(ref Pages);
            int page = int.Parse(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["page"].ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new GroupPage(rows.Skip((page - 1) * 50).Take(50).ToArray(), page, 50, rows.Length)) });
        }
    }

    private sealed class RecentHosts(Guid id) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/internal/v1/agent-packages/fleet")
            {
                FleetRuntime runtime = new(id, "0.1.0-preview.10", "win-x64", null, DateTimeOffset.UtcNow, 30, 1);
                FleetRow row = new(id, id, "Recent heartbeat host", "host.example", "", runtime, AgentConnectionState.Online, null, null, true, null);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new FleetPage([row], null, [], [])) };
            }
            if (request.RequestUri!.AbsolutePath == "/internal/v1/agent-connections/recent")
            {
                AgentConnectionStatus status = new(id, AgentConnectionState.Online, DateTimeOffset.UtcNow, 90)
                    { RuntimeVersion = "0.1.0-preview.10", FailedModuleCount = 1 };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { status }) };
            }
            Assert.AreEqual("/internal/v1/resource-names", request.RequestUri.AbsolutePath);
            ResourceNameQuery? names = await request.Content!.ReadFromJsonAsync<ResourceNameQuery>(token);
            Assert.AreEqual(id, Assert.ContainsSingle(names!.DeviceIds));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResourceNames(new() { [id] = "Recent heartbeat host" }, [])) };
        }
    }

    private sealed class OverviewDevice(Guid id, bool suppliesBinding) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (suppliesBinding)
            {
                DeviceAgentOverview binding = new(new(id, 0, true), new(Guid.CreateVersion7(), 0, now, null));
                DeviceOverviewPage summary = new([new(id, "Remote monitored host", "host.example", [], true, true, new byte[8], binding)],
                    1, 50, HasMore: false);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(summary) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DevicePage(
                [new(id, "Remote monitored host", "host.example", [], true, true, false, now, now, Convert.ToBase64String(new byte[8]))], 1, 50, 1)) });
        }
    }
    private sealed class OverviewPing : IPingStatusReader
    {
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) =>
            Task.FromResult(new DevicePingStatus(id, [new(targets[0], null, "central", Reachability.Reachable, "可達", PingOutcome.Success, 1, DateTimeOffset.UtcNow, false)]));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DevicePingStatus>>(devices.ToDictionary(x => x.Id,
                x => new DevicePingStatus(x.Id, [new(x.Targets[0], null, "central", Reachability.Reachable, "可達", PingOutcome.Success, 1, DateTimeOffset.UtcNow, false)])));
    }

    private sealed class OnlineAgentStatus : IAgentOverviewReader
    {
        public HeartbeatChanges? History { get; set; }
        public DateTimeOffset? LastBeforeOutage { get; set; }
        public bool Fail { get; set; }
        internal bool ReceivedBinding { get; private set; }

        public Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<DeviceAgentOverview> devices, CancellationToken token)
        {
            ReceivedBinding = true;
            Assert.IsNotNull(Assert.ContainsSingle(devices).Registration);
            return GetConnectionsAsync(devices.Select(device => device.Device.DeviceId).ToArray(), token);
        }

        public Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<Guid> deviceIds, CancellationToken token) =>
            Fail ? throw new HttpRequestException("Host service unavailable") :
                Task.FromResult<IReadOnlyDictionary<Guid, AgentConnectionStatus>>(deviceIds.ToDictionary(id => id,
                    id => new AgentConnectionStatus(id, LastBeforeOutage.HasValue ? AgentConnectionState.Offline : AgentConnectionState.Online,
                        LastBeforeOutage ?? DateTimeOffset.UtcNow, 90)
                        { RuntimeVersion = "0.1.0-preview.10", FailedModuleCount = 1, Changes = History }));
    }
    [TestMethod]
    [TestCategory("Browser")]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Workspace_RendersIndependentHealthCardsAndNavigation() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Guid deviceId = Guid.CreateVersion7(); Guid hostId = Guid.CreateVersion7(); Guid serviceId = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WorkspaceOverview overview = new(
            new(2, 1, [new(deviceId, "Loopback router", "127.0.0.1", "不可達", now, 0), new(hostId, "Taipei database", "host.example", "可達", now, 2)])
                { Healthy = 1, Affected = 1, RecentChanges = [new(deviceId, now.AddMinutes(-1), MonitoringChangeKind.PingOffline, "127.0.0.1", "Loopback router")] },
            new(1, 1, [new(hostId, "Taipei database", "host.example", "離線", now, 0)]) { Healthy = 0, Affected = 1 },
            new(1, 1, [new(serviceId, "Orders", "prod", "未知或資料不足", now, 1)]) { Healthy = 0, Affected = 0 },
            [new(Guid.CreateVersion7(), "Taipei")], false, now)
        {
            Insights = new(now.AddDays(-1), now, 6, Enumerable.Range(0, 6).Select(index =>
                new HostLoad(index == 0 ? hostId : Guid.CreateVersion7(), 87 - index * 14, now, 28 + index * 11, now,
                    62 + index * 6, now, "D:", 12345678900, index == 0 ? "Taipei database" : $"Edge-{index:00}")).ToArray(),
                [new(serviceId, Enumerable.Range(0, 24).Select(i => i switch
                {
                    0 => ServiceHealthState.Unknown, 8 => ServiceHealthState.Degraded, 12 => ServiceHealthState.Unhealthy,
                    _ => ServiceHealthState.Healthy
                }).ToArray(), TimeSpan.FromMinutes(27), TimeSpan.FromHours(23), "Orders")])
        };
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IWorkspaceOverviewClient>();
                services.AddSingleton<IWorkspaceOverviewClient>(new OverviewClient(overview));
                services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => new OverviewGroups());
            });
        });
        factory.UseKestrel(0); factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1486, Height = 1058 } });
        IPage page = await browserContext.NewPageAsync();
        string url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        await page.GotoAsync(url + "/workspace");
        await Assertions.Expect(page.Locator(".host-pressure, .stability-grid")).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.WaitForURLAsync("**/workspace", new() { Timeout = 15000 });
        await page.GetByRole(AriaRole.Heading, new() { Name = "監控總覽" }).WaitForAsync();
        await Assertions.Expect(page.Locator(".stat").Filter(new() { HasText = "設備可達" }).Locator(".value")).ToHaveTextAsync("1 / 2");
        await Assertions.Expect(page.Locator(".stat").Filter(new() { HasText = "服務正常" }).Locator(".value")).ToHaveTextAsync("0 / 1");
        await Assertions.Expect(page.Locator(".stat").Filter(new() { HasText = "Agent 心跳正常" }).Locator(".value")).ToHaveTextAsync("0 / 1");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "群組監控對象" })).ToHaveCountAsync(0);
        foreach ((string title, string path) in new[] { ("設備可達", "/devices"), ("服務正常", "/services") })
        {
            await page.GetByRole(AriaRole.Link, new() { Name = title, Exact = true }).ClickAsync();
            ILocator inventory = page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Link, new() { Name = "查看完整清單" });
            await Assertions.Expect(inventory).ToHaveAttributeAsync("href", path);
            await page.GoBackAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".overview-cards .stat")).ToHaveCountAsync(4);
        }
        await page.GetByRole(AriaRole.Link, new() { Name = "Loopback router" }).WaitForAsync();
        await Assertions.Expect(page.Locator(".monitoring-overview .list")).ToContainTextAsync("Ping · 離線");
        await Assertions.Expect(page.Locator(".monitoring-overview .list")).Not.ToContainTextAsync("Taipei database");
        Assert.AreEqual(0, await page.Locator(".rail a[href='/settings']").CountAsync());
        Assert.IsGreaterThan(0, await page.Locator(".rail a[href='/services']").CountAsync());
        await page.Locator(".group-filter summary").WaitForAsync();
        await Assertions.Expect(page.Locator(".load-point")).ToHaveCountAsync(6);
        await Assertions.Expect(page.Locator(".pressure-row:visible").First).ToContainTextAsync("Taipei database");
        await page.Locator(".pressure-picker label").Last.ClickAsync();
        await Assertions.Expect(page.Locator(".pressure-row:visible").First).ToContainTextAsync("Edge-05");
        await Assertions.Expect(page.Locator(".pressure-row:visible").First).ToContainTextAsync("D:");
        await page.Locator(".pressure-ranking:visible summary").ClickAsync();
        await Assertions.Expect(page.Locator(".pressure-row:visible")).ToHaveCountAsync(6);
        await page.RunAndWaitForResponseAsync(() => page.EvaluateAsync("document.dispatchEvent(new Event('visibilitychange'))"),
            response => response.Url.Contains("_live=1", StringComparison.Ordinal), new() { Timeout = 20000 });
        await page.WaitForFunctionAsync("!document.documentElement.hasAttribute('data-live-refresh')");
        await Assertions.Expect(page.Locator(".pressure-picker input:checked")).ToHaveValueAsync("Disk");
        await Assertions.Expect(page.Locator(".pressure-row:visible")).ToHaveCountAsync(6);
        await page.Locator(".pressure-picker label").First.ClickAsync();
        await Assertions.Expect(page.Locator(".stability-cells .Unhealthy")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator(".stability-row")).ToHaveAttributeAsync("href", $"/services/{serviceId:D}/health?healthHours=24#checks");
        await Assertions.Expect(page.Locator(".pressure-row:visible").First).ToHaveAttributeAsync("href", $"/devices/{hostId:D}?tab=performance&minutes=1440");
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
        {
            Directory.CreateDirectory(evidence);
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "desktop.png"), FullPage = true });
            await page.SetViewportSizeAsync(390, 844);
            await page.WaitForFunctionAsync("() => document.documentElement.scrollWidth <= window.innerWidth");
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "mobile.png"), FullPage = true });
        }
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        await page.GetByRole(AriaRole.Link, new() { Name = "Loopback router" }).ClickAsync();
        await page.WaitForURLAsync($"**/devices/{deviceId:D}*");
    }, context.CancellationToken);

    private sealed class OverviewClient(WorkspaceOverview overview) : IWorkspaceOverviewClient
    {
        public Task<WorkspaceOverview?> GetAsync(CancellationToken cancellationToken = default, Guid? groupId = null, bool includeGroups = true) =>
            Task.FromResult<WorkspaceOverview?>(includeGroups ? overview : overview with { Groups = [] });
    }


}
