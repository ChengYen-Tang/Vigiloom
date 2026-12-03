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
            var replay = new Replay();
            var inbox = new Inbox();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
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
                    services.RemoveAll<IAgentReplayPolicy>();
                    services.AddSingleton<IAgentReplayPolicy>(replay);
                    services.RemoveAll<IAgentInboxSettings>();
                    services.AddSingleton<IAgentInboxSettings>(inbox);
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
                fields["Input.HeartbeatSeconds"] = "90";
                fields["Input.SettingsPollSeconds"] = "";
                fields["Input.BatchIntervalSeconds"] = "";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, "transport", token);
                Assert.AreEqual(90, settings.Overrides.HeartbeatSeconds);
                Assert.Contains("設定已儲存", WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token)));
                int version = settings.Version;
                using HttpResponseMessage refreshed = await admin.GetAsync(saved.RequestMessage!.RequestUri, token);
                Assert.AreEqual(HttpStatusCode.OK, refreshed.StatusCode);
                Assert.AreEqual(version, settings.Version);
                using FormUrlEncodedContent staleForm = new(fields);
                using HttpResponseMessage conflict = await admin.PostAsync(saved.RequestMessage.RequestUri, staleForm, token);
                string conflictText = WebUtility.HtmlDecode(await conflict.Content.ReadAsStringAsync(token));
                Assert.Contains("設定已被其他操作變更", conflictText);
                Assert.DoesNotContain("設定已儲存", conflictText);
                Assert.AreEqual(version, settings.Version);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token);
                Assert.AreEqual("90", fields["Input.HeartbeatSeconds"]);
                fields["Input.HeartbeatSeconds"] = "";
                fields["Input.SettingsPollSeconds"] = "";
                fields["Input.BatchIntervalSeconds"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, "transport", token);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-metrics");
                var settingsVersion = settings.Version;
                fields["MetricInput.HostIntervalSeconds"] = "50";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, "metrics", token);
                Assert.AreEqual(50, metrics.Overrides.HostIntervalSeconds);
                Assert.IsNull(settings.Overrides.HeartbeatSeconds);
                Assert.AreEqual(settingsVersion, settings.Version);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-capacity");
                fields["CapacityInput.PayloadMiB"] = "128";
                fields["CapacityInput.BatchCount"] = "200";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, "capacity", token);
                Assert.AreEqual(128L * 1024 * 1024, capacity.Overrides.PayloadBytes);
                Assert.AreEqual(200, capacity.Overrides.BatchCount);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "3600";
                fields["InventoryInput.CollectCommandLine"] = "true";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, path, fields, "inventory", token);
                Assert.AreEqual(3600, inventory.Overrides.ScanIntervalSeconds);
                Assert.IsTrue(inventory.Overrides.CollectCommandLine);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "";
                fields["InventoryInput.CollectCommandLine"] = "";
                using HttpResponseMessage reset = await SaveAndReadAsync(admin, path, fields, "inventory", token);
                Assert.IsNull(inventory.Overrides.ScanIntervalSeconds);
                Assert.IsNull(inventory.Overrides.CollectCommandLine);
            }
            const string globalPath = "/settings/agents";
            using (var page = await admin.GetAsync(globalPath, token))
            {
                Assert.Contains("參數不會傳送到平台", WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(token)));
                var fields = await FormFields(page, token, "agent-inventory");
                fields["InventoryInput.ScanIntervalSeconds"] = "3600";
                fields["InventoryInput.CollectCommandLine"] = "true";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, globalPath, fields, "inventory", token);
                var body = (await new HtmlParser().ParseDocumentAsync(await saved.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
                Assert.Contains("目前目標值：收集路徑，所有參數遮罩", body);
                Assert.IsTrue(inventory.Overrides.CollectCommandLine);
            }
            using (var page = await admin.GetAsync(globalPath, token))
            {
                var fields = await FormFields(page, token, "agent-capacity");
                fields["CapacityInput.PayloadMiB"] = "128";
                fields["CapacityInput.BatchCount"] = "200";
                using HttpResponseMessage saved = await SaveAndReadAsync(admin, globalPath, fields, "capacity", token);
                Assert.IsNull(capacity.LastDeviceId);
            }
            using (var page = await admin.GetAsync(globalPath, token))
            {
                var fields = await FormFields(page, token, "agent-replay");
                fields["ReplayInput.Confirmed"] = "true";
                using HttpResponseMessage changed = await SaveAndReadAsync(admin, globalPath, fields, "replay", token);
                Assert.AreEqual(AgentReplayPhase.Grace, replay.Current.Phase);
                Assert.Contains("過渡期已開始", WebUtility.HtmlDecode(await changed.Content.ReadAsStringAsync(token)));
            }
            using (var page = await admin.GetAsync(globalPath, token))
            {
                var fields = await FormFields(page, token, "agent-replay");
                fields["ReplayInput.Confirmed"] = "true";
                using HttpResponseMessage changed = await SaveAndReadAsync(admin, globalPath, fields, "replay", token);
                Assert.AreEqual(AgentReplayPhase.Enforced, replay.Current.Phase);
            }
            using (var page = await admin.GetAsync(globalPath, token))
            {
                var fields = await FormFields(page, token, "agent-inbox-cutover");
                fields["Cutover.Confirmed"] = "true";
                using var activated = await admin.PostAsync(globalPath, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, activated.StatusCode);
                Assert.IsTrue(inbox.Current.CleanupReady);
            }
            Dictionary<string, string> inboxConfirmation;
            using (var page = await admin.GetAsync(globalPath, token))
            {
                var fields = await FormFields(page, token, "agent-inbox-retention");
                fields["Input.ReplaySeconds"] = "86400"; fields["Input.RetentionDays"] = "2";
                using var preview = await admin.PostAsync(globalPath, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument confirmation = await new HtmlParser().ParseDocumentAsync(await preview.Content.ReadAsStringAsync(token), token);
                Assert.IsNull(confirmation.QuerySelector("#inbox-replay"));
                Assert.IsNull(confirmation.QuerySelector("#inbox-days"));
                inboxConfirmation = await FormFields(preview, token, "agent-inbox-retention");
                Assert.AreEqual("confirm", inboxConfirmation["Input.ConfirmationToken"]);
            }
            using (var saved = await admin.PostAsync(globalPath, new FormUrlEncodedContent(inboxConfirmation), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
                Assert.AreEqual(2, inbox.Current.RetentionDays);
            }
        }, context.CancellationToken);

    private static async Task<HttpResponseMessage> SaveAndReadAsync(HttpClient client, string path,
        Dictionary<string, string> fields, string section, CancellationToken token)
    {
        using FormUrlEncodedContent form = new(fields);
        using HttpResponseMessage post = await client.PostAsync(path, form, token);
        Assert.AreEqual(HttpStatusCode.Redirect, post.StatusCode);
        Uri destination = new(client.BaseAddress!, post.Headers.Location!);
        Assert.AreEqual(path + "?saved=" + section, destination.PathAndQuery);
        Assert.AreEqual("#agent-" + section + "-section", destination.Fragment);
        return await client.GetAsync(destination, token);
    }

    private static async Task<Dictionary<string, string>> FormFields(HttpResponseMessage response, CancellationToken token, string name = "agent-settings")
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
    private sealed class Replay : IAgentReplayPolicy
    {
        public AgentReplayPolicyView Current { get; private set; } = new(AgentReplayPhase.Disabled, null, null, null, "version");
        public Task<AgentReplayPolicyView> GetAsync(CancellationToken token) => Task.FromResult(Current);
        public Task<AgentReplayPolicyView?> TransitionAsync(AgentReplayPhase target, string version, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(Current.Version, version);
            Assert.AreEqual(Current.Phase == AgentReplayPhase.Disabled ? AgentReplayPhase.Grace : AgentReplayPhase.Enforced, target);
            Current = new(target, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), target == AgentReplayPhase.Enforced ? DateTimeOffset.UtcNow : null,
                target == AgentReplayPhase.Grace ? "next-version" : "enforced-version");
            return Task.FromResult<AgentReplayPolicyView?>(Current);
        }
    }
    private sealed class Inbox : IAgentInboxSettings
    {
        public AgentInboxSettingsSnapshot Current { get; private set; } = new(86400, 7, false, 0, null, "inbox-1");
        public Task<AgentInboxSettingsSnapshot> GetAsync(CancellationToken token) => Task.FromResult(Current);
        public Task<bool> ActivateCleanupAsync(string version, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(Current.Version, version);
            Current = Current with { CleanupReady = true, Version = "inbox-2" };
            return Task.FromResult(true);
        }
        public Task<AgentInboxSettingsPreview?> PreviewAsync(int replaySeconds, int retentionDays, string version, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(Current.Version, version);
            return Task.FromResult<AgentInboxSettingsPreview?>(new(Current.ReplaySeconds, Current.RetentionDays, replaySeconds, retentionDays, 0, 0, DateTimeOffset.UtcNow, version, "confirm"));
        }
        public Task<bool> UpdateAsync(int replaySeconds, int retentionDays, string version, string? confirmationToken, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(Current.Version, version); Assert.AreEqual("confirm", confirmationToken);
            Current = Current with { ReplaySeconds = replaySeconds, RetentionDays = retentionDays, Version = "inbox-3" };
            return Task.FromResult(true);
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
            { Content = JsonContent.Create(new DeviceDetails(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "version")) });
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
