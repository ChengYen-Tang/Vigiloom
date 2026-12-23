using Vigiloom.Infrastructure.Clients.Packages;
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using Vigiloom.Infrastructure.Clients.Network;
using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Devices;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AgentSettingsFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanSaveAndResetDeviceOverride() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid deviceId = Guid.CreateVersion7();
            Settings settings = new();
            Metrics metrics = new();
            Capacity capacity = new();
            InventoryHandler inventory = new(deviceId);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Security:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAgentSettings>();
                    services.AddSingleton<IAgentSettings>(settings);
                    services.RemoveAll<IAgentSettingsStatusReader>();
                    services.AddSingleton<IAgentSettingsStatusReader>(settings);
                    services.RemoveAll<IAgentMetricSettings>();
                    services.AddSingleton<IAgentMetricSettings>(metrics);
                    services.RemoveAll<IAgentQueueCapacitySettings>();
                    services.AddSingleton<IAgentQueueCapacitySettings>(capacity);
                    services.AddHttpClient<RemotePingStatusReader>().ConfigurePrimaryHttpMessageHandler(() => new Unavailable());
                    services.AddHttpClient<RemoteAgentStatus>().ConfigurePrimaryHttpMessageHandler(() => new Unavailable());
                    services.AddHttpClient<RemoteAgentOwnership>().ConfigurePrimaryHttpMessageHandler(() => new Unavailable());
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceResponse(deviceId));
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => inventory);
                });
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string root = $"/devices/{deviceId:D}/agent-settings?listSearch=lab&listFilter=Reachable&listPage=2";
            string path = root + "&section=transport";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string>? fields = await FormFields(page, token);
                fields["SettingsInput.HeartbeatSeconds"] = "90";
                fields["SettingsInput.SettingsPollSeconds"] = "";
                fields["SettingsInput.BatchIntervalSeconds"] = "";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(90, settings.Overrides.HeartbeatSeconds);
                saved.EnsureSuccessStatusCode();
                int version = settings.Version;
                using HttpResponseMessage refreshed = await admin.GetAsync(saved.RequestMessage!.RequestUri, token);
                Assert.AreEqual(HttpStatusCode.OK, refreshed.StatusCode);
                Assert.AreEqual(version, settings.Version);
                using FormUrlEncodedContent staleForm = new(fields);
                using HttpResponseMessage conflict = await admin.PostAsync(saved.RequestMessage.RequestUri, staleForm, token);
                string conflictText = WebUtility.HtmlDecode(await conflict.Content.ReadAsStringAsync(token));
                Assert.Contains("無法儲存設定", conflictText);
                Assert.AreEqual(version, settings.Version);
            }
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string>? fields = await FormFields(page, token);
                Assert.AreEqual("90", fields["SettingsInput.HeartbeatSeconds"]);
                fields["SettingsInput.HeartbeatSeconds"] = "";
                fields["SettingsInput.SettingsPollSeconds"] = "";
                fields["SettingsInput.BatchIntervalSeconds"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, token);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
            }
            path = root + "&section=metrics";
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string>? fields = await FormFields(page, token, "agent-metrics");
                int settingsVersion = settings.Version;
                fields["MetricsInput.HostIntervalSeconds"] = "50";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(50, metrics.Overrides.HostIntervalSeconds);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
                Assert.AreEqual(settingsVersion, settings.Version);
            }
            path = root + "&section=queue";
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string> fields = await FormFields(page, token, "agent-queue");
                fields["QueueInput.PayloadBytes"] = "128";
                fields["QueueInput.BatchCount"] = "200";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(128L * 1024 * 1024, capacity.Overrides.PayloadBytes);
                Assert.AreEqual(200, capacity.Overrides.BatchCount);
            }
            path = root + "&section=features";
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string> fields = await FormFields(page, token, "agent-features");
                fields["FeaturesInput.Metrics"] = "false";
                fields["FeaturesInput.Yara"] = "true";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(new AgentFeatureOverrides(AgentFeatures.Yara, AgentFeatures.Metrics), settings.Overrides.Features);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
            }
            path = root + "&section=inventory";
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string>? fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "3600";
                fields["InventoryInput.CollectCommandLine"] = "true";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(3600, inventory.Overrides.ScanIntervalSeconds);
                Assert.IsTrue(inventory.Overrides.CollectCommandLine);
            }
            using (HttpResponseMessage page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string>? fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "";
                fields["InventoryInput.CollectCommandLine"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, token);
                Assert.IsNull(inventory.Overrides.ScanIntervalSeconds);
                Assert.IsNull(inventory.Overrides.CollectCommandLine);
            }
            const string globalPath = "/settings/agents?section=queue";
            using (HttpResponseMessage page = await admin.GetAsync(globalPath, token))
            {
                Dictionary<string, string> fields = await FormFields(page, token, "agent-queue");
                fields["QueueInput.PayloadBytes"] = "128";
                fields["QueueInput.BatchCount"] = "200";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, globalPath, fields, token);
                Assert.IsNull(capacity.LastDeviceId);
            }
        }, context.CancellationToken);

    private static async Task<HttpResponseMessage> SaveAndReadAsync(HttpClient client, string path,
        Dictionary<string, string> fields, CancellationToken token)
    {
        using FormUrlEncodedContent form = new(fields);
        using HttpResponseMessage post = await client.PostAsync(path, form, token);
        Assert.AreEqual(HttpStatusCode.Redirect, post.StatusCode);
        Uri destination = new(client.BaseAddress!, post.Headers.Location!);
        Assert.AreEqual(path, destination.PathAndQuery);
        return await client.GetAsync(destination, token);
    }

    private static async Task<Dictionary<string, string>> FormFields(HttpResponseMessage response, CancellationToken token, string name = "agent-transport")
    {
        response.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument doc = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = doc.QuerySelectorAll(".agent-collection form").Single();
        Assert.AreEqual(name, form.QuerySelector("input[name='_handler']")?.GetAttribute("value"));
        string section = name["agent-".Length..];
        Assert.Contains($"section={section}", doc.QuerySelector(".agent-collection a[aria-current=page]")?.GetAttribute("href") ?? "");
        if (response.RequestMessage!.RequestUri!.AbsolutePath.StartsWith("/devices/", StringComparison.Ordinal))
            Assert.Contains("tab=agent&listSearch=lab&listFilter=Reachable&listPage=2", doc.QuerySelector(".workspace-dialog-close")?.GetAttribute("href") ?? "");
        return form.QuerySelectorAll("input[name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
    }
    private sealed class Metrics : IAgentMetricSettings
    {
        private int version;
        public AgentMetricSettingsOverrides Overrides { get; private set; } = new(null, null);
        public Task<AgentMetricSettingsView?> GetAsync(Guid? deviceId, CancellationToken token) => Task.FromResult<AgentMetricSettingsView?>(View(deviceId));
        public Task<AgentMetricSettingsView?> UpdateAsync(Guid? deviceId, AgentMetricSettingsUpdate update, Guid actorId, CancellationToken token)
        {
            if (update.Version != version.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Task.FromResult<AgentMetricSettingsView?>(null);
            Overrides = update.Overrides;
            version++;
            return Task.FromResult<AgentMetricSettingsView?>(View(deviceId));
        }
        private AgentMetricSettingsView View(Guid? id)
        {
            AgentMetricSettings baseline = AgentMetricSettings.Default;
            AgentMetricSettings effective = baseline with { HostIntervalSeconds = Overrides.HostIntervalSeconds ?? baseline.HostIntervalSeconds };
            return new(id, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentMetricSettingsSnapshot.Create(effective), AgentMetricSettingsSnapshot.Create(baseline));
        }
    }
    private sealed class Capacity : IAgentQueueCapacitySettings
    {
        private int version;
        public Guid? LastDeviceId { get; private set; }
        public AgentQueueCapacityOverrides Overrides { get; private set; } = new(null, null);
        public Task<AgentQueueCapacityView?> GetAsync(Guid? deviceId, CancellationToken token) => Task.FromResult<AgentQueueCapacityView?>(View(deviceId));
        public Task<AgentQueueCapacityView?> UpdateAsync(Guid? deviceId, AgentQueueCapacityUpdate update, Guid actorId, CancellationToken token)
        {
            if (update.Version != version.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Task.FromResult<AgentQueueCapacityView?>(null);
            LastDeviceId = deviceId;
            Overrides = update.Overrides;
            version++;
            return Task.FromResult<AgentQueueCapacityView?>(View(deviceId));
        }
        private AgentQueueCapacityView View(Guid? id)
        {
            AgentQueueCapacity baseline = AgentQueueCapacity.Default;
            AgentQueueCapacity effective = baseline with { PayloadBytes = Overrides.PayloadBytes ?? baseline.PayloadBytes,
                BatchCount = Overrides.BatchCount ?? baseline.BatchCount };
            return new(id, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentQueueCapacitySnapshot.Create(effective), AgentQueueCapacitySnapshot.Create(baseline));
        }
    }
    private sealed class Settings : IAgentSettings, IAgentSettingsStatusReader
    {
        Task<AgentSettingsStatus?> IAgentSettingsStatusReader.GetAsync(Guid deviceId, CancellationToken token) =>
            Task.FromResult<AgentSettingsStatus?>(null);

        private int version;
        public int Version => version;
        public AgentSettingsOverrides Overrides { get; private set; } = new(null, null, null);
        public Task<AgentSettingsView?> GetAsync(Guid? deviceId, CancellationToken token) => Task.FromResult<AgentSettingsView?>(View(deviceId));
        public Task<AgentSettingsView?> UpdateAsync(Guid? deviceId, AgentSettingsUpdate update, Guid actorId, CancellationToken token)
        {
            if (update.Version != version.ToString(System.Globalization.CultureInfo.InvariantCulture)) return Task.FromResult<AgentSettingsView?>(null);
            Overrides = update.Overrides;
            version++;
            return Task.FromResult<AgentSettingsView?>(View(deviceId));
        }
        private AgentSettingsView View(Guid? id)
        {
            AgentSettings baseline = AgentSettings.Default;
            AgentSettings effective = baseline with { HeartbeatSeconds = Overrides.HeartbeatSeconds ?? baseline.HeartbeatSeconds,
                SettingsPollSeconds = Overrides.SettingsPollSeconds ?? baseline.SettingsPollSeconds,
                BatchIntervalSeconds = Overrides.BatchIntervalSeconds ?? baseline.BatchIntervalSeconds };
            return new(id, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentSettingsSnapshot.Create(effective), AgentSettingsSnapshot.Create(baseline));
        }
    }
    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class DeviceResponse(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(new byte[8]))) });
    }
    private sealed class InventoryHandler(Guid deviceId) : HttpMessageHandler
    {
        private int version;
        public InventorySettingsOverrides Overrides { get; private set; } = new(null, null);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/internal/v1/inventory-settings", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Put)
            {
                System.Text.Json.JsonElement body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
                System.Text.Json.JsonElement update = body.GetProperty("update");
                if (update.GetProperty("version").GetString() != version.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    return new(HttpStatusCode.Conflict);
                System.Text.Json.JsonElement values = update.GetProperty("overrides");
                System.Text.Json.JsonElement interval = values.GetProperty("scanIntervalSeconds");
                System.Text.Json.JsonElement commandLine = values.GetProperty("collectCommandLine");
                Overrides = new(interval.ValueKind == System.Text.Json.JsonValueKind.Null ? null : interval.GetInt32(),
                    commandLine.ValueKind == System.Text.Json.JsonValueKind.Null ? null : commandLine.GetBoolean());
                version++;
            }
            else Assert.AreEqual(HttpMethod.Get, request.Method);
            InventorySettings baseline = InventorySettings.Default;
            InventorySettings effective = baseline with { ScanIntervalSeconds = Overrides.ScanIntervalSeconds ?? baseline.ScanIntervalSeconds,
                CollectCommandLine = Overrides.CollectCommandLine ?? baseline.CollectCommandLine };
            InventorySettingsView view = new(request.RequestUri.Query.Length == 0 ? null : deviceId, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                InventorySettingsSnapshot.Create(effective), InventorySettingsSnapshot.Create(baseline));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(view) };
        }
    }
}
