using System.Net;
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
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var device = Guid.CreateVersion7(); var agent = Guid.CreateVersion7(); var thresholds = new Thresholds();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IHostMetricThresholds>(); services.AddSingleton<IHostMetricThresholds>(thresholds); });
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            var group = Guid.CreateVersion7();
            var path = $"/devices/{device:D}/metric-threshold?agentId={agent:D}&kind=1&source=test.cpu&dimension=core%2B1&hours=168&page=1&group={group:D}";
            using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using var page = await admin.GetAsync(path, token);
            var fields = await FormFieldsAsync(page, "metric-threshold-edit", token);
            fields["Input.Value"] = "invalid"; fields["Input.FreshnessSeconds"] = "300";
            fields["Input.Comparison"] = "AtLeast"; fields["Input.Enabled"] = "true";
            using (var invalid = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                Assert.Contains("設定無效", WebUtility.HtmlDecode(await invalid.Content.ReadAsStringAsync(token)));
            Assert.IsFalse(thresholds.Updated);
            fields["Input.Value"] = "40";
            using (var saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                var location = new Uri(admin.BaseAddress!, saved.Headers.Location!);
                Assert.AreEqual($"/devices/{device:D}", location.AbsolutePath);
                Assert.AreEqual("#host-monitoring", location.Fragment);
                var query = System.Web.HttpUtility.ParseQueryString(location.Query);
                Assert.AreEqual("metrics", query["tab"]);
                Assert.AreEqual(group.ToString("D"), query["group"]);
                Assert.AreEqual("core+1", query["dimension"]);
                Assert.AreEqual("168", query["hours"]);
                Assert.AreEqual("1", query["page"]);
            }
            Assert.IsTrue(thresholds.Updated);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorPreviewsAndConfirmsHostMetricRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var retention = new MetricRetention();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IHostMetricRetentionSettings>(); services.AddSingleton<IHostMetricRetentionSettings>(retention); });
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/agents/metric-retention";
            using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using var page = await admin.GetAsync(path, token);
            var fields = await FormFieldsAsync(page, "host-metric-retention", token);
            fields["Input.RawDays"] = "10"; fields["Input.RollupDays"] = "60";
            using var preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            var confirm = await FormFieldsAsync(preview, "host-metric-retention", token);
            Assert.AreEqual("confirmation", confirm["Input.ConfirmationToken"]);
            confirm["Input.RawDays"] = "10"; confirm["Input.RollupDays"] = "60";
            using var saved = await admin.PostAsync(path, new FormUrlEncodedContent(confirm), token);
            Assert.Contains("保存設定已儲存", WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token)));
            Assert.IsTrue(retention.Updated);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorPreviewsAndConfirmsRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var retention = new Retention();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IPingRetentionSettings>(); services.AddSingleton<IPingRetentionSettings>(retention); });
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/ping/retention?settingsSearch=Ping";
            using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using var page = await admin.GetAsync(path, token);
            Dictionary<string, string> fields = await FormFieldsAsync(page, "preview-retention", token);
            fields["Input.RawDays"] = "20"; fields["Input.RollupDays"] = "300";
            using var preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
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
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var settings = new Settings();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => { services.RemoveAll<IPingSettings>(); services.AddSingleton<IPingSettings>(settings); });
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/ping?settingsSearch=Ping";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using var page = await admin.GetAsync(path, token);
            var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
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
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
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
    private sealed class MetricRetention : IHostMetricRetentionSettings
    {
        public bool Updated { get; private set; }
        public Task<HostMetricRetentionSnapshot> GetAsync(CancellationToken token) => Task.FromResult(new HostMetricRetentionSnapshot(30, 365, "v1"));
        public Task<HostMetricRetentionPreview?> PreviewAsync(HostMetricRetentionPreviewRequest input, Guid actor, CancellationToken token)
        {
            Assert.AreNotEqual(Guid.Empty, actor); Assert.AreEqual(new HostMetricRetentionPreviewRequest(10, 60, "v1"), input);
            return Task.FromResult<HostMetricRetentionPreview?>(new(10, 60, DateTimeOffset.UtcNow, 5, 2, "v1", "confirmation"));
        }
        public Task<HostMetricRetentionSnapshot?> UpdateAsync(HostMetricRetentionInput input, Guid actor, CancellationToken token)
        {
            Assert.AreNotEqual(Guid.Empty, actor); Assert.AreEqual(new HostMetricRetentionInput(10, 60, "v1", "confirmation"), input);
            Updated = true; return Task.FromResult<HostMetricRetentionSnapshot?>(new(10, 60, "v2"));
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
