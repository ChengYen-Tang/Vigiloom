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
using Vigiloom.Web.Devices;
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
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var deviceId = Guid.CreateVersion7();
            var settings = new Settings();
            var metrics = new Metrics();
            var capacity = new Capacity();
            var inventory = new InventoryHandler(deviceId);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                    services.RemoveAll<IAgentMetricSettings>();
                    services.AddSingleton<IAgentMetricSettings>(metrics);
                    services.RemoveAll<IAgentQueueCapacitySettings>();
                    services.AddSingleton<IAgentQueueCapacitySettings>(capacity);
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceResponse(deviceId));
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => inventory);
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            var path = $"/devices/{deviceId:D}/agent-settings";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token);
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
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token);
                Assert.AreEqual("90", fields["SettingsInput.HeartbeatSeconds"]);
                fields["SettingsInput.HeartbeatSeconds"] = "";
                fields["SettingsInput.SettingsPollSeconds"] = "";
                fields["SettingsInput.BatchIntervalSeconds"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, token);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-metrics");
                var settingsVersion = settings.Version;
                fields["MetricsInput.HostIntervalSeconds"] = "50";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(50, metrics.Overrides.HostIntervalSeconds);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
                Assert.AreEqual(settingsVersion, settings.Version);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                Dictionary<string, string> fields = await FormFields(page, token, "agent-queue");
                fields["QueueInput.PayloadBytes"] = "128";
                fields["QueueInput.BatchCount"] = "200";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(128L * 1024 * 1024, capacity.Overrides.PayloadBytes);
                Assert.AreEqual(200, capacity.Overrides.BatchCount);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "3600";
                fields["InventoryInput.CollectCommandLine"] = "true";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, token);
                Assert.AreEqual(3600, inventory.Overrides.ScanIntervalSeconds);
                Assert.IsTrue(inventory.Overrides.CollectCommandLine);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "";
                fields["InventoryInput.CollectCommandLine"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, token);
                Assert.IsNull(inventory.Overrides.ScanIntervalSeconds);
                Assert.IsNull(inventory.Overrides.CollectCommandLine);
            }
            const string globalPath = "/settings/agents";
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
        var doc = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = doc.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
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
            var baseline = AgentMetricSettings.Default;
            var effective = baseline with { HostIntervalSeconds = Overrides.HostIntervalSeconds ?? baseline.HostIntervalSeconds };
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
            var baseline = AgentQueueCapacity.Default;
            var effective = baseline with { PayloadBytes = Overrides.PayloadBytes ?? baseline.PayloadBytes,
                BatchCount = Overrides.BatchCount ?? baseline.BatchCount };
            return new(id, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentQueueCapacitySnapshot.Create(effective), AgentQueueCapacitySnapshot.Create(baseline));
        }
    }
    private sealed class Settings : IAgentSettings
    {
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
            var baseline = AgentSettings.Default;
            var effective = baseline with { HeartbeatSeconds = Overrides.HeartbeatSeconds ?? baseline.HeartbeatSeconds,
                SettingsPollSeconds = Overrides.SettingsPollSeconds ?? baseline.SettingsPollSeconds,
                BatchIntervalSeconds = Overrides.BatchIntervalSeconds ?? baseline.BatchIntervalSeconds };
            return new(id, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentSettingsSnapshot.Create(effective), AgentSettingsSnapshot.Create(baseline));
        }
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
                var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
                var update = body.GetProperty("update");
                if (update.GetProperty("version").GetString() != version.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    return new(HttpStatusCode.Conflict);
                var values = update.GetProperty("overrides");
                var interval = values.GetProperty("scanIntervalSeconds");
                var commandLine = values.GetProperty("collectCommandLine");
                Overrides = new(interval.ValueKind == System.Text.Json.JsonValueKind.Null ? null : interval.GetInt32(),
                    commandLine.ValueKind == System.Text.Json.JsonValueKind.Null ? null : commandLine.GetBoolean());
                version++;
            }
            else Assert.AreEqual(HttpMethod.Get, request.Method);
            var baseline = InventorySettings.Default;
            var effective = baseline with { ScanIntervalSeconds = Overrides.ScanIntervalSeconds ?? baseline.ScanIntervalSeconds,
                CollectCommandLine = Overrides.CollectCommandLine ?? baseline.CollectCommandLine };
            var view = new InventorySettingsView(request.RequestUri.Query.Length == 0 ? null : deviceId, Overrides, version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                InventorySettingsSnapshot.Create(effective), InventorySettingsSnapshot.Create(baseline));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(view) };
        }
    }
}
