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
using Vigiloom.Web.Operations;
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
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var handler = new RetentionHandler(telemetry);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    if (telemetry) services.AddHttpClient<TelemetryRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => handler);
                    else services.AddHttpClient<AuditRetentionAccess>().ConfigurePrimaryHttpMessageHandler(() => handler);
                });
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            var path = telemetry ? "/settings/service-reception/retention" : "/settings/audit/retention";
            var name = telemetry ? "telemetry-retention" : "audit-retention";
            using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            async Task<Dictionary<string, string>> Fields(HttpResponseMessage response)
            {
                response.EnsureSuccessStatusCode();
                var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
                return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            }
            void Values(Dictionary<string, string> fields)
            {
                if (!telemetry) { fields["Input.Days"] = "30"; return; }
                fields["Input.LogDays"] = "10"; fields["Input.TraceDays"] = "5";
                fields["Input.MetricRawDays"] = "10"; fields["Input.MetricRollupDays"] = "60"; fields["Input.HealthDays"] = "60";
            }
            using var page = await admin.GetAsync(path, token);
            var fields = await Fields(page); Values(fields);
            using var preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            var confirm = await Fields(preview); Assert.AreEqual("confirmation", confirm["Input.ConfirmationToken"]); Values(confirm);
            using var saved = await admin.PostAsync(path, new FormUrlEncodedContent(confirm), token);
            Assert.Contains("保存設定已儲存", WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token)));
            Assert.IsTrue(handler.Updated);
        }, context.CancellationToken);

    private sealed class RetentionHandler(bool telemetry) : HttpMessageHandler
    {
        public bool Updated { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var root = telemetry ? "/internal/v1/telemetry-retention" : "/internal/v1/history/retention";
            Assert.AreEqual(request.Method == HttpMethod.Post ? root + "/preview" : root, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json(telemetry ? (object)new TelemetryRetentionSnapshot(14, 7, "v1") : new AuditRetentionSnapshot(365, "v1"));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            var input = body.GetProperty(telemetry ? "input" : "settings");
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
