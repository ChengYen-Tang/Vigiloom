using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ServiceDiscoveryFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanCreateSourceAndApproveCandidate() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var source = Guid.CreateVersion7(); var candidate = Guid.CreateVersion7(); var service = Guid.CreateVersion7();
            var resource = new CandidateHandler(source, candidate, service);
            var sources = new SourcesHandler(source);
            var health = new HealthHandler(service);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteCandidateAdministration>().ConfigurePrimaryHttpMessageHandler(() => resource);
                    services.AddHttpClient<SourceManagement>().ConfigurePrimaryHttpMessageHandler(() => sources);
                    services.AddHttpClient<HealthAdmin>().ConfigurePrimaryHttpMessageHandler(() => health);
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            using var anonymous = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/service-discovery";
            var approveApi = $"/api/v1/service-discovery/candidates/{candidate:D}/approve";
            using (var denied = await anonymous.PostAsync(approveApi, null, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (var denied = await reader.PostAsync(approveApi, null, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await admin.PostAsync(approveApi, null, token)) Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.IsFalse(resource.Approved);
            const string sourcesApi = "/api/v1/service-discovery/sources/";
            using (var denied = await anonymous.PostAsJsonAsync(sourcesApi, new ServiceSourceRequest("Collector"), token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (var denied = await reader.PostAsJsonAsync(sourcesApi, new ServiceSourceRequest("Collector"), token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await admin.PostAsJsonAsync(sourcesApi, new ServiceSourceRequest("Collector"), token)) Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "source-create", token);
                fields["CreateSource.Name"] = "Collector";
                using var created = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                Assert.Contains("test-once-only-secret", await created.Content.ReadAsStringAsync(token));
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var html = await page.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain("test-once-only-secret", html);
                var document = await new HtmlParser().ParseDocumentAsync(html, token);
                var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "service-approve");
                var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
                fields["ConfirmApproval.Id"] = candidate.ToString("D");
                fields[$"approve-{candidate:N}"] = "true";
                fields[$"health-{candidate:N}"] = "https://user:password@example.com/health";
                using (var invalid = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
                    Assert.IsFalse(resource.Approved);
                }
                fields[$"health-{candidate:N}"] = "https://orders.example.com/health";
                using var approved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, approved.StatusCode);
                Assert.Contains($"/services/{service:D}?joining=true", approved.Headers.Location?.OriginalString ?? "");
                Assert.IsTrue(resource.Approved);
                Assert.AreEqual(3, health.Attempts);
            }
            resource.Approved = false;
            health.Fail = true;
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "service-approve", token);
                fields["ConfirmApproval.Id"] = candidate.ToString("D");
                fields[$"approve-{candidate:N}"] = "true";
                fields[$"health-{candidate:N}"] = "https://orders.example.com/health";
                using var approved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                var html = await approved.Content.ReadAsStringAsync(token);
                Assert.IsTrue(resource.Approved);
                Assert.Contains("/settings/service-health?service=", html);
                Assert.Contains("https://orders.example.com/health", html);
            }
            resource.Approved = false;
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "service-approve", token);
                fields["ConfirmApproval.Id"] = candidate.ToString("D");
                fields[$"approve-{candidate:N}"] = "true";
                using var approved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, approved.StatusCode);
                Assert.Contains($"/services/{service:D}?joining=true", approved.Headers.Location?.OriginalString ?? "");
                Assert.IsTrue(resource.Approved);
                Assert.AreEqual(4, health.Attempts);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "source-rotate", token);
                fields["RotateSource.Selection"] = $"{source:D}:{sources.Version}";
                fields["RotateSource.Confirm"] = "true";
                using var rotated = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, rotated.StatusCode);
                Assert.Contains("test-rotated-secret", await rotated.Content.ReadAsStringAsync(token));
                Assert.IsTrue(sources.Rotated);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "source-revoke", token);
                fields["ConfirmRevocation.Id"] = source.ToString("D");
                fields[$"revoke-{source:N}"] = "true";
                using var revoked = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, revoked.StatusCode);
                Assert.IsTrue(sources.Revoked);
            }
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> HiddenFields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class SourcesHandler(Guid source) : HttpMessageHandler
    {
        public string Version { get; } = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        public bool Created { get; private set; }
        public bool Rotated { get; private set; }
        public bool Revoked { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual("/internal/v1/observation-sources", path);
                ServiceSourceSummary[] items = Created ? [new(source, "Collector", DateTimeOffset.UtcNow, Revoked ? DateTimeOffset.UtcNow : null, Version)] : [];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(items) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            if (path.EndsWith("/rotate", StringComparison.Ordinal))
            {
                Assert.AreEqual($"/internal/v1/observation-sources/{source:D}/rotate", path);
                Assert.AreEqual(Version, body.GetProperty("version").GetString());
                Rotated = true;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new SourceRotationResult(SourceRotationStatus.Rotated, "test-rotated-secret")) };
            }
            if (path.EndsWith("/revoke", StringComparison.Ordinal))
            {
                Assert.AreEqual($"/internal/v1/observation-sources/{source:D}/revoke", path);
                Revoked = true;
                return new(HttpStatusCode.NoContent);
            }
            Assert.AreEqual("/internal/v1/observation-sources", path);
            Assert.AreEqual("Collector", body.GetProperty("name").GetString());
            Created = true;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new SourceCredentialIssue(source, "test-once-only-secret")) };
        }
    }
    private sealed class CandidateHandler(Guid source, Guid candidate, Guid service) : HttpMessageHandler
    {
        public bool Approved { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                ApplicationCandidateInfo[] items = Approved ? [] : [new(candidate, source, "orders", "prod", "Orders", "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Collector")];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(items) });
            }
            Assert.AreEqual($"/internal/v1/application-candidates/{candidate:D}/approve", request.RequestUri!.AbsolutePath);
            Approved = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ApplicationApprovalResult(ApplicationApprovalStatus.Approved, service)) });
        }
    }

    private sealed class HealthHandler(Guid service) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public bool Fail { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/internal/v1/health-admin/targets", request.RequestUri!.AbsolutePath);
            var command = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: token);
            var input = command.GetProperty("input");
            Assert.AreEqual(service, input.GetProperty("serviceId").GetGuid());
            Assert.AreEqual("https://orders.example.com/health", input.GetProperty("settings").GetProperty("endpoint").GetString());
            Attempts++;
            if (Fail) return new(HttpStatusCode.InternalServerError);
            var status = Attempts switch { 1 => HealthTargetStatus.NotFound, 2 => HealthTargetStatus.Unavailable, _ => HealthTargetStatus.Saved };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HealthTargetResult(status)) };
        }
    }
}
