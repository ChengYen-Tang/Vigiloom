using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CustomBaselineFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanSaveReviewAndExplainBaseline() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var source = Guid.CreateVersion7(); var revision = Guid.CreateVersion7(); var device = Guid.CreateVersion7();
            var security = new Security(source, revision, device);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => security));
            });
            using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/baseline-checks";
            using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using var page = await admin.GetAsync(path, token);
            var draft = await Fields(page, "custom-baseline", token);
            draft["Input.Title"] = "SSH permissions"; draft["Input.Platform"] = "ubuntu:24.04";
            draft["Input.Target"] = "/etc/ssh/sshd_config"; draft["Input.Expected"] = "0600";
            using (var staged = await admin.PostAsync(path, new FormUrlEncodedContent(draft), token)) Assert.AreEqual(HttpStatusCode.Redirect, staged.StatusCode);
            Assert.IsTrue(security.Staged);
            var reviewPath = $"{path}?source={source:D}&revision={revision:D}";
            using var review = await admin.GetAsync(reviewPath, token);
            var approval = await Fields(review, "custom-baseline-approval", token);
            using (var approved = await admin.PostAsync(reviewPath, new FormUrlEncodedContent(approval), token))
                Assert.Contains("版本已啟用", WebUtility.HtmlDecode(await approved.Content.ReadAsStringAsync(token)));
            Assert.IsTrue(security.Approved);
            var key = $"{BaselineSources.LocalPrefix}{source:D}";
            Guid group = Guid.CreateVersion7();
            string exceptionPath = $"/devices/{device:D}/baseline-exception?source={Uri.EscapeDataString(key)}&revision={revision:D}&group={group:D}";
            string expectedReturn = $"/devices/{device:D}?group={group:D}#baseline-title";
            using HttpResponseMessage exceptionPage = await admin.GetAsync(exceptionPath, token);
            string markup = await exceptionPage.Content.ReadAsStringAsync(token);
            Assert.Contains(expectedReturn, WebUtility.HtmlDecode(markup));
            using (HttpResponseMessage denied = await reader.GetAsync(exceptionPath, token))
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            var exception = await Fields(exceptionPage, "baseline-exception", token);
            exception["Input.Reason"] = "Temporary exception";
            using (HttpResponseMessage saved = await admin.PostAsync(exceptionPath, new FormUrlEncodedContent(exception), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
                Uri destination = new(admin.BaseAddress!, saved.Headers.Location!);
                Assert.AreEqual(expectedReturn, destination.PathAndQuery + destination.Fragment);
            }
            Assert.IsTrue(security.ExceptionRecorded);
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> Fields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class Security(Guid source, Guid revision, Guid device) : HttpMessageHandler
    {
        public bool Staged { get; private set; }
        public bool Approved { get; private set; }
        public bool ExceptionRecorded { get; private set; }
        private readonly BaselineCheck check = new("draft", "SSH permissions", "linux", ["ubuntu:24.04"], BaselineSources.LinuxShadowOperation,
            "/etc/ssh/sshd_config", "0600", "", "管理員自訂");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
                if (path.EndsWith("/stage", StringComparison.Ordinal))
                {
                    var actual = body.GetProperty("check").Deserialize<BaselineCheck>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    Assert.AreEqual(check.Title, actual!.Title); Assert.AreEqual(check.Target, actual.Target); Assert.AreEqual(check.Expected, actual.Expected);
                    Staged = true; return Json(new CustomBaselineStageResult(CustomBaselineStageStatus.Staged, source, revision));
                }
                if (path.EndsWith("/activation", StringComparison.Ordinal))
                {
                    Assert.AreEqual(revision, body.GetProperty("input").GetProperty("revisionId").GetGuid());
                    Approved = true; return Json(IntelligencePublicationResult.Published);
                }
                Assert.AreEqual($"/internal/v1/devices/{device:D}/baseline-exceptions", path);
                Assert.AreEqual("Temporary exception", body.GetProperty("input").GetProperty("reason").GetString());
                ExceptionRecorded = true; return Json(BaselineExceptionStatus.Recorded);
            }
            if (path.EndsWith("/draft", StringComparison.Ordinal)) return Json(new CustomBaselineDraft(check, "source-version"));
            if (path.EndsWith("/active", StringComparison.Ordinal)) return Json(new BaselineSourceSnapshot(BaselineSourceAvailability.NoActiveRevision, source, null, null, null, null));
            if (path.EndsWith("/page", StringComparison.Ordinal)) return Json(1);
            Assert.AreEqual($"/internal/v1/devices/{device:D}/baseline", path);
            return Json(new DeviceBaselineView(device, null, 3600,
                [new($"{BaselineSources.LocalPrefix}{source:D}", "check", check.Title, BaselineSourceAvailability.Ready, null, null, check, source, revision)]));
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
