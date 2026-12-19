using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Agent;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MonitoringSettingsPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanSetMetricThresholdAndInvalidValuesDoNotSave() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid device = Guid.CreateVersion7(); Guid agent = Guid.CreateVersion7(); Thresholds thresholds = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostMetricThresholds>();
                    services.AddSingleton<IHostMetricThresholds>(thresholds);
                    services.AddHttpClient<RemoteHostMetrics>().ConfigurePrimaryHttpMessageHandler(() => new MetricSample(agent));
                });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            Guid group = Guid.CreateVersion7();
            string path = $"/devices/{device:D}/metric-threshold?agentId={agent:D}&kind=1&source=test.cpu&dimension=core%2B1&hours=168&page=1&group={group:D}";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            Dictionary<string, string> fields = await FormFieldsAsync(page, "host-threshold", token);
            fields["Input.Value"] = "101"; fields["Input.Freshness"] = "300";
            fields["Input.Comparison"] = "AtLeast"; fields["Input.Enabled"] = "true";
            using (HttpResponseMessage invalid = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                Assert.Contains("無法儲存閾值", WebUtility.HtmlDecode(await invalid.Content.ReadAsStringAsync(token)));
            Assert.IsFalse(thresholds.Updated);
            fields["Input.Value"] = "40";
            using (HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                Uri location = new(admin.BaseAddress!, saved.Headers.Location!);
                Assert.AreEqual($"/devices/{device:D}", location.AbsolutePath);
                System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(location.Query);
                Assert.AreEqual("performance", query["tab"]);
                Assert.AreEqual(group.ToString("D"), query["group"]);
            }
            Assert.IsTrue(thresholds.Updated);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorPreviewsAndConfirmsRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Retention retention = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IPingRetentionSettings>(); services.AddSingleton<IPingRetentionSettings>(retention); });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/ping/retention?settingsSearch=Ping";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector("dialog a[data-dialog-close][href='/settings?search=Ping']"));
            Assert.IsNotNull(document.QuerySelector("dialog .tabs a[href='/settings/ping?settingsSearch=Ping']"));
            Assert.IsNotNull(document.QuerySelector("dialog .tabs a[aria-current='page'][href='/settings/ping/retention?settingsSearch=Ping']"));
            Dictionary<string, string> fields = await FormFieldsAsync(page, "preview-retention", token);
            fields["Input.RawDays"] = "20"; fields["Input.RollupDays"] = "300";
            using HttpResponseMessage preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Dictionary<string, string> confirm = await FormFieldsAsync(preview, "confirm-retention", token);
            Assert.AreEqual("confirmation", confirm["Input.Confirmation"]);
            confirm["Input.RawDays"] = "20"; confirm["Input.RollupDays"] = "300";
            using HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(confirm), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.EndsWith(path + "&saved=True", saved.Headers.Location?.OriginalString);
            Assert.IsTrue(retention.Updated);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorCanSaveAndStaleOrInvalidSettingsAreRejected() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Settings settings = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IPingSettings>(); services.AddSingleton<IPingSettings>(settings); });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            foreach ((string search, string target) in new (string, string)[]
            {
                ("Agent 心跳", "/settings/agents?section=transport"),
                ("Trace", "/settings/trace-quota"),
                ("應用穩定性", "/settings/stability"),
                ("觀測 健康歷史", "/settings/telemetry-retention"),
                ("OTLP", "/account/api-credentials?otlp=true"),
                ("Ping 保存", "/settings/ping/retention"),
                ("封存", "/devices/archived")
            })
            {
                string directory = await admin.GetStringAsync("/settings?search=" + Uri.EscapeDataString(search), token);
                AngleSharp.Html.Dom.IHtmlDocument results = await new HtmlParser().ParseDocumentAsync(directory, token);
                string href = results.QuerySelectorAll(".settings-sections a").Single().GetAttribute("href")!;
                Assert.AreEqual(target + (target.Contains('?') ? "&" : "?") + "settingsSearch=" + Uri.EscapeDataString(search), href);
            }
            const string path = "/settings/ping?settingsSearch=Ping";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector("dialog[data-workspace-dialog] a[data-dialog-close][href='/settings?search=Ping']"));
            Dictionary<string, string> fields = await FormFieldsAsync(page, "ping-schedule", token);
            fields["Input.IntervalSeconds"] = "9"; fields["Input.TimeoutSeconds"] = "2"; fields["Input.FailureThreshold"] = "3";
            fields["Input.SuccessThreshold"] = "2"; fields["Input.MaxConcurrency"] = "64";
            using (HttpResponseMessage invalid = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                Assert.Contains("請輸入有效的排程設定", WebUtility.HtmlDecode(await invalid.Content.ReadAsStringAsync(token)));
            Assert.AreEqual(0, settings.Writes);
            fields["Input.IntervalSeconds"] = "30";
            using (HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                Assert.EndsWith(path + "&saved=True", saved.Headers.Location?.OriginalString);
            }
            Assert.AreEqual(1, settings.Writes);
            using (HttpResponseMessage stale = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                Assert.Contains("設定已被變更", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> FormFieldsAsync(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }

    private sealed class Settings : IPingSettings
    {
        public int Writes { get; private set; }
        public Task<PingSettingsSnapshot> GetAsync(CancellationToken token) => Task.FromResult(new PingSettingsSnapshot(30, 2, 3, 2, 64, Writes == 0 ? "v1" : "v2"));
        public Task<PingSettingsSnapshot?> UpdateAsync(PingSettingsInput input, Guid actor, CancellationToken token)
        {
            Assert.AreNotEqual(Guid.Empty, actor);
            if (input.Version != "v1" || Writes != 0) return Task.FromResult<PingSettingsSnapshot?>(null);
            Writes++;
            return Task.FromResult<PingSettingsSnapshot?>(new(input.IntervalSeconds, input.TimeoutSeconds, input.FailureThreshold, input.SuccessThreshold, input.MaxConcurrency, "v2"));
        }
    }
    private sealed class Retention : IPingRetentionSettings
    {
        public bool Updated { get; private set; }
        public Task<PingRetentionSnapshot> GetAsync(CancellationToken token) => Task.FromResult(new PingRetentionSnapshot(30, 365, "v1"));
        public Task<PingRetentionPreview?> PreviewAsync(PingRetentionPreviewRequest input, Guid actor, CancellationToken token)
        {
            Assert.AreNotEqual(Guid.Empty, actor); Assert.AreEqual(new PingRetentionPreviewRequest(20, 300, "v1"), input);
            return Task.FromResult<PingRetentionPreview?>(new(20, 300, DateTimeOffset.UtcNow, 5, 2, "v1", "confirmation"));
        }
        public Task<PingRetentionSnapshot?> UpdateAsync(PingRetentionInput input, Guid actor, CancellationToken token)
        {
            Assert.AreNotEqual(Guid.Empty, actor); Assert.AreEqual(new PingRetentionInput(20, 300, "v1", "confirmation"), input);
            Updated = true; return Task.FromResult<PingRetentionSnapshot?>(new(20, 300, "v2"));
        }
    }
    private sealed class MetricSample(Guid agent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            HostMetricValue value = new(now, now, AgentMetricKind.CpuTotalPercent, "test.cpu", "core+1", 15) { AgentId = agent };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostMetricPage([value], null)) });
        }
    }
    private sealed class Thresholds : IHostMetricThresholds
    {
        public bool Updated { get; private set; }
        public Task<HostMetricThresholdStatus?> GetAsync(Guid deviceId, Guid agentId, AgentMetricKind kind, string source, string? dimension, CancellationToken token) =>
            Task.FromResult<HostMetricThresholdStatus?>(new(HostMetricThresholdState.NotConfigured, null, DateTimeOffset.UtcNow, null, null));
        public Task<HostMetricThresholdView?> UpdateAsync(Guid deviceId, Guid agentId, AgentMetricKind kind, string source, string? dimension,
            HostMetricThresholdInput input, Guid actor, CancellationToken token)
        {
            Assert.AreEqual("test.cpu", source); Assert.AreEqual(40, input.Value); Assert.AreNotEqual(Guid.Empty, actor);
            Updated = true;
            return Task.FromResult<HostMetricThresholdView?>(new(Guid.CreateVersion7(), deviceId, agentId, kind, source, dimension,
                input.Enabled, input.Comparison, input.Value, input.FreshnessSeconds, "v1"));
        }
    }
}
