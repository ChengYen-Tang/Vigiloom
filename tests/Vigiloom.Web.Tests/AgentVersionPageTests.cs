using Vigiloom.Infrastructure.Clients.Packages;
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using Vigiloom.Infrastructure.Clients.Network;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Devices;
using Vigiloom.Web.AgentVersions;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AgentVersionPageTests(TestContext context)
{
    [TestMethod]
    public Task ShowsUpdateStatusAndRestrictsAssignmentToAdministrator() =>
        IdentityCases.ExecuteAsync(async (identity, token) =>
        {
            Guid device = Guid.CreateVersion7(); Guid agent = Guid.CreateVersion7(); Guid package = Guid.CreateVersion7();
            Versions? versions = new(agent, package);
            Diagnostics diagnostics = new(agent);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(device));
                    services.RemoveAll<IAgentRegistration>(); services.AddSingleton<IAgentRegistration>(new Registration(agent));
                    services.RemoveAll<IAgentStatusReader>(); services.AddSingleton<IAgentStatusReader>(new AgentStatus());
                    services.AddSingleton<IWatchdogReader>(diagnostics);
                    services.RemoveAll<IAgentVersionClient>(); services.AddSingleton<IAgentVersionClient>(versions);
                    services.RemoveAll<IDeviceInventoryAgent>(); services.AddSingleton<IDeviceInventoryAgent>(new InventoryOwner(agent));
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new InventoryHandler(device, agent));
                    services.AddHttpClient<RemoteAgentStatus>().ConfigurePrimaryHttpMessageHandler(() => new UnavailableStatus());
                    services.AddHttpClient(nameof(RemoteGroupManagement)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Get));
                    services.AddHttpClient(nameof(RemoteAgentSettings)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Get));
                    services.AddHttpClient(nameof(RemotePingStatusReader)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Post));
                });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            Guid group = Guid.CreateVersion7();
            string path = $"/devices/{device:D}?tab=agent&group={group:D}&listSearch=lab&listFilter=Unreachable&listPage=2";
            string editUrl = $"/devices/{device:D}/agent-version?group={group:D}&listSearch=lab&listFilter=Unreachable&listPage=2";
            using (HttpResponseMessage response = await admin.GetAsync(editUrl, token))
            {
                response.EnsureSuccessStatusCode();
                string body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                Assert.Contains($"href=\"{path}\"", body);
                Assert.Contains("1.2.3 · win-x64", body);
                Assert.Contains("1.1.1", body);
                Assert.Contains("assign-agent-package", body);
            }
            using (HttpResponseMessage rollback = await admin.GetAsync(editUrl + "&rollback=true", token))
            {
                rollback.EnsureSuccessStatusCode();
                string htmlRollback = WebUtility.HtmlDecode(await rollback.Content.ReadAsStringAsync(token));
                Assert.Contains($"/settings/agent-packages?device={device:D}&group={group:D}&rollback=true&listSearch=lab&listFilter=Unreachable&listPage=2", htmlRollback);
            }
            using (HttpResponseMessage denied = await reader.GetAsync(editUrl, token))
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);

            versions.Result = AgentUpdateResultKind.Succeeded;
            string pending = WebUtility.HtmlDecode(await reader.GetStringAsync(path, token));
            Assert.Contains("等待回報", pending);
            Assert.Contains("2026-11-01 12:00", pending);
            versions.CurrentId = versions.ResultId;
            versions.Result = AgentUpdateResultKind.RolledBack;
            using HttpResponseMessage page = await reader.GetAsync(path, token);
            page.EnsureSuccessStatusCode();
            string html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(token));
            Assert.Contains("已回滾", html);
            Assert.DoesNotContain("等待回報", html);
            Assert.DoesNotContain("assign-agent-package", html);
            Assert.DoesNotContain(editUrl, html);
            Assert.Contains("尚無 Updater 回報", html);
            diagnostics.Enabled = true;
            string readerView = WebUtility.HtmlDecode(await reader.GetStringAsync(path, token));
            Assert.Contains("重複故障，已暫停", readerView);
            Assert.DoesNotContain("agent-management/diagnostics", readerView);
            string adminView = WebUtility.HtmlDecode(await admin.GetStringAsync(path, token));
            string actions = $"/api/v1/agent-management/diagnostics/{device:D}/{agent:D}/";
            Assert.Contains(actions + "restart?group=", adminView);
            Assert.Contains(actions + "collect?group=", adminView);
            Assert.Contains(actions + "download?group=", adminView);
            Assert.Contains("__RequestVerificationToken", adminView);
            diagnostics.Stale = true;
            string stale = WebUtility.HtmlDecode(await admin.GetStringAsync(path, token));
            Assert.Contains("回報已過期", stale);
            Assert.DoesNotContain(actions + "restart", stale);
        }, context.CancellationToken);

    private sealed class Diagnostics(Guid agent) : IWatchdogReader
    {
        public bool Enabled { get; set; }
        public bool Stale { get; set; }
        public Task<WatchdogView?> ReadAsync(Guid deviceId, int page, CancellationToken token)
        {
            DateTimeOffset at = DateTimeOffset.UtcNow.AddMinutes(Stale ? -5 : 0);
            return Task.FromResult<WatchdogView?>(Enabled ? new(agent, at, "1.0.0",
                new(at, AgentCondition.Failed, 0, 1, false, 3, true, false, null), null, null, false, null,
                [new(Guid.CreateVersion7(), at.AddMinutes(-5), at, AgentCondition.Failed, false, 4, 2, 1234, false)], false) : null);
        }
    }

    private sealed class UnavailableStatus : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class DeviceHandler(Guid device) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(device, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }
    private sealed class Registration(Guid agent) : IAgentRegistration
    {
        public Task<DeviceAgents?> GetDeviceAgentsAsync(Guid deviceId, CancellationToken token) => Task.FromResult<DeviceAgents?>(new([new(agent, 1, DateTimeOffset.UtcNow, null)], [], 1));
        public Task<EnrollmentIssue> IssueAsync(Guid deviceId, Guid actorId, CancellationToken token) => Task.FromResult(new EnrollmentIssue(AgentIdentityStatus.Invalid));
        public Task<AgentIdentityStatus> RevokeAsync(Guid agentId, Guid actorId, CancellationToken token) => Task.FromResult(AgentIdentityStatus.Invalid);
        public Task<AgentIdentityStatus> RevokeEnrollmentAsync(Guid id, Guid actorId, CancellationToken token) => Task.FromResult(AgentIdentityStatus.Invalid);
    }
    private sealed class AgentStatus : IAgentStatusReader
    {
        public Task<AgentConnectionStatus?> GetAsync(Guid id, CancellationToken token) => Task.FromResult<AgentConnectionStatus?>(new(id, AgentConnectionState.Offline, DateTimeOffset.UtcNow, 90));
    }
    private sealed class InventoryOwner(Guid agent) : IDeviceInventoryAgent
    {
        public Task<(bool Exists, Guid? AgentId)> ResolveAsync(Guid deviceId, CancellationToken token) => Task.FromResult<(bool, Guid?)>((true, agent));
    }
    private sealed class InventoryHandler(Guid device, Guid agent) : HttpMessageHandler
    {
        private readonly Guid snapshot = Guid.CreateVersion7();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (request.RequestUri!.AbsolutePath.EndsWith("/integrity/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceIntegrityView(device, agent, [])) });
            if (!request.RequestUri.AbsolutePath.Contains("/inventory/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            object result = request.RequestUri!.AbsolutePath.EndsWith("/inventory/", StringComparison.Ordinal)
                ? new DeviceInventoryView(device, agent, [new(InventorySource.HostSystem, now, InventoryOutcome.Complete,
                    InventoryCompletion.Complete, null, now, snapshot, now, 1, 1)])
                : new InventorySnapshotChunkView(snapshot, InventorySource.HostSystem, now, 0, 1,
                    [new InventoryEntry("host", "host", AgentVersion: "1.1.0")]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
    private sealed class Versions(Guid agent, Guid package) : IAgentVersionClient
    {
        public Guid ResultId { get; } = Guid.CreateVersion7();
        public Guid CurrentId { get; set; } = Guid.CreateVersion7();
        public AgentUpdateResultKind Result { get; set; } = AgentUpdateResultKind.Failed;
        public Task<AgentVersionAssignmentView?> GetAsync(Guid id, CancellationToken token) => Task.FromResult<AgentVersionAssignmentView?>(new(agent, package, "1.2.3", "win-x64", DateTimeOffset.UtcNow, "version", true,
            "1.1.1", "win-x64", DateTimeOffset.UtcNow, new(ResultId, "1.2.3", Result,
                new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 1, 12, 1, 0, TimeSpan.Zero), false, AgentUpdateFailure.Interrupted)) { UpdateId = CurrentId });
        public Task<AgentPackagePage> PackagesAsync(int page, CancellationToken token) => Task.FromResult(new AgentPackagePage([new(package, "1.2.3", "win-x64", 1, new string('a', 64)) { Cached = true }], 1, false));
        public Task<VersionAssignmentResult> SetAsync(Guid id, AgentVersionAssignmentUpdate update, CancellationToken token) => Task.FromResult(VersionAssignmentResult.Saved);
    }
}
