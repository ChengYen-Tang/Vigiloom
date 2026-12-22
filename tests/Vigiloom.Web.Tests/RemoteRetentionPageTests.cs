using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteRetentionPageTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AdministratorPreviewsAndConfirmsRetention(bool telemetry) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            RetentionHandler handler = new(telemetry);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    if (telemetry) services.AddHttpClient<TelemetryRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => handler);
                    else services.AddHttpClient<AuditRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => handler);
                });
            });
            using HttpClient admin = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            string path = telemetry ? "/settings/telemetry-retention" : "/settings/audit?source=accounts&page=2&retention=true";
            string previewForm = telemetry ? "preview-telemetry" : "preview-audit-retention";
            string confirmForm = telemetry ? "confirm-telemetry" : "confirm-audit-retention";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            async Task<Dictionary<string, string>> Fields(HttpResponseMessage response, string name)
            {
                response.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                if (!telemetry)
                {
                    Assert.IsNull(document.QuerySelector("dialog [role=dialog], dialog input[name=start]"));
                    Assert.IsTrue(document.QuerySelector("dialog [data-dialog-close]")!.GetAttribute("href")!
                        .EndsWith("/settings/audit?source=accounts&page=2", StringComparison.Ordinal));
                }
                AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
                return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            }
            void Values(Dictionary<string, string> fields)
            {
                if (!telemetry) { fields["Input.Days"] = "30"; return; }
                fields["Input.LogDays"] = "10"; fields["Input.TraceDays"] = "5";
                fields["Input.RawDays"] = "10"; fields["Input.RollupDays"] = "60"; fields["Input.HealthDays"] = "60";
            }
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            Dictionary<string, string> fields = await Fields(page, previewForm); Values(fields);
            using HttpResponseMessage preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Dictionary<string, string> confirm = await Fields(preview, confirmForm); Assert.AreEqual("confirmation", confirm["Input.Confirmation"]); Values(confirm);
            using HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(confirm), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.IsTrue(handler.Updated);
        }, context.CancellationToken);

    [TestMethod]
    public Task StabilitySettingsAllowAdministratorOnlyAndPreserveSubmittedPolicy() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            StabilityHandler handler = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient<TelemetryRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => handler));
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient anonymous = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/stability";
            using HttpResponseMessage signedOut = await anonymous.GetAsync(path, token);
            using HttpResponseMessage denied = await reader.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.Redirect, signedOut.StatusCode);
            Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            foreach ((string language, string heading) in new (string, string)[]
                { ("en", "Stability"), ("zh-Hans", "稳定性条件"), ("zh-TW", "穩定性條件") })
            {
                using HttpResponseMessage culture = await admin.GetAsync($"/culture/set?culture={language}&returnUrl={path}", token);
                using HttpResponseMessage localized = await admin.GetAsync(path, token);
                AngleSharp.Html.Dom.IHtmlDocument view = await new HtmlParser().ParseDocumentAsync(await localized.Content.ReadAsStringAsync(token), token);
                Assert.AreEqual(heading, view.QuerySelector("dialog .tabs [aria-current]")?.TextContent);
            }
            using HttpResponseMessage page = await admin.GetAsync(path, token);
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x =>
                x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "stability");
            Dictionary<string, string> fields = form.QuerySelectorAll("input[type=hidden][name]")
                .ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.BeforeMinutes"] = "4";
            fields["Input.AfterMinutes"] = "3";
            fields["Input.BufferMinutes"] = "12";
            fields["Input.ErrorPercent"] = "20";
            fields["Input.CpuPercent"] = "87.5";
            fields["Input.Memory"] = "1.5";
            fields["Input.MemoryUnit"] = "GB";
            fields["Input.MinimumRequests"] = "5";
            using HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.IsNotNull(saved.Headers.Location);
            Assert.AreEqual("/settings/stability?saved=true",
                new Uri(admin.BaseAddress!, saved.Headers.Location).PathAndQuery);
            Assert.AreEqual(new StabilitySettings(4, 3, 12, 0.2, null, 0.875, 1_500_000_000, 5), handler.Settings.Settings);
            string settings = await admin.GetStringAsync(path + "?settingsSearch=CPU", token);
            AngleSharp.Html.Dom.IHtmlDocument edited = await new HtmlParser().ParseDocumentAsync(settings, token);
            Assert.AreEqual("87.5", edited.QuerySelector("input[name='Input.CpuPercent']")?.GetAttribute("value"));
            Assert.AreEqual("1.5", edited.QuerySelector("input[name='Input.Memory']")?.GetAttribute("value"));
            Assert.AreEqual("GB", edited.QuerySelector("select[name='Input.MemoryUnit'] option[selected]")?.GetAttribute("value"));
            Assert.AreEqual("/settings?search=CPU", edited.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            Assert.AreSequenceEqual(
            [
                "/settings/telemetry-retention?settingsSearch=CPU",
                "/settings/stability?settingsSearch=CPU",
                "/settings/otlp-networks?settingsSearch=CPU"
            ], edited.QuerySelectorAll("dialog .tabs a").Select(link => link.GetAttribute("href")), SequenceOrder.InAnyOrder);

            fields["Input.ErrorPercent"] = "";
            fields["Input.CpuPercent"] = "";
            fields["Input.Memory"] = "512";
            fields["Input.MemoryUnit"] = "MB";
            using HttpResponseMessage cleared = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, cleared.StatusCode);
            Assert.AreEqual(new StabilitySettings(4, 3, 12, null, null, null, 512_000_000, 5), handler.Settings.Settings);

        }, context.CancellationToken);

    private sealed class StabilityHandler : HttpMessageHandler
    {
        internal StabilitySettingsView Settings { get; private set; } = new(new(3, 2, 10, null, null, null, null, 10), "revision");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/internal/v1/stability/settings", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(Settings) };
            Assert.AreEqual(HttpMethod.Put, request.Method);
            StabilitySettingsView? update = await request.Content!.ReadFromJsonAsync<StabilitySettingsView>(cancellationToken: token);
            Assert.IsNotNull(update);
            Assert.AreEqual(Settings.Version, update.Version);
            Settings = update;
            return new(HttpStatusCode.NoContent);
        }
    }

    private sealed class RetentionHandler(bool telemetry) : HttpMessageHandler
    {
        public bool Updated { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string root = telemetry ? "/internal/v1/telemetry-retention" : "/internal/v1/history/retention";
            Assert.AreEqual(request.Method == HttpMethod.Post ? root + "/preview" : root, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json(telemetry ? (object)new TelemetryRetentionSnapshot(14, 7, "v1") : new AuditRetentionSnapshot(365, "v1"));
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            JsonElement input = body.GetProperty(telemetry ? "input" : "settings");
            Assert.AreEqual("v1", input.GetProperty("version").GetString());
            if (telemetry)
            {
                Assert.AreEqual(10, input.GetProperty("logDays").GetInt32()); Assert.AreEqual(5, input.GetProperty("traceDays").GetInt32());
                Assert.AreEqual(10, input.GetProperty("metricRawDays").GetInt32()); Assert.AreEqual(60, input.GetProperty("metricRollupDays").GetInt32());
                Assert.AreEqual(60, input.GetProperty("healthDays").GetInt32());
            }
            else Assert.AreEqual(30, input.GetProperty("days").GetInt32());
            if (request.Method == HttpMethod.Post)
                return Json(telemetry ? (object)new TelemetryRetentionPreview(10, 5, DateTimeOffset.UtcNow, 1, 1, "v1", "confirmation", 10, 60, HealthDays: 60)
                    : new AuditRetentionPreview(30, DateTimeOffset.UtcNow, 1, "v1", "confirmation"));
            Assert.AreEqual(HttpMethod.Put, request.Method);
            Assert.AreEqual("confirmation", input.GetProperty("confirmationToken").GetString());
            Updated = true;
            return Json(telemetry ? (object)new TelemetryRetentionSnapshot(10, 5, "v2", 10, 60, 60) : new AuditRetentionSnapshot(30, "v2"));
        }
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
