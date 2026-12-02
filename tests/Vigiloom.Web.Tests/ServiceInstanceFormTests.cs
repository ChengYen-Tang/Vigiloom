using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Resources;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ServiceInstanceFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanSetPolicyAndRetireInstance() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var service = Guid.CreateVersion7(); var instance = Guid.CreateVersion7();
            var observation = new InstanceHandler(service, instance);
            var resources = new ServicesHandler(service);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<InstanceManagement>().ConfigurePrimaryHttpMessageHandler(() => observation);
                    services.AddHttpClient<RemoteApplicationManagement>().ConfigurePrimaryHttpMessageHandler(() => resources);
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            var path = $"/settings/service-instances?service={service:D}";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            var group = Guid.CreateVersion7();
            var focused = $"{path}&returnToService=true&group={group:D}";
            using (HttpResponseMessage paged = await admin.GetAsync($"{path}&services=2&page=2", token))
            {
                paged.EnsureSuccessStatusCode();
                AngleSharp.Dom.IDocument document = await new HtmlParser().ParseDocumentAsync(await paged.Content.ReadAsStringAsync(token), token);
                Assert.IsEmpty(document.QuerySelectorAll("main li"));
                Assert.AreEqual("所選服務：Orders", document.QuerySelector("section:has(tbody) p")?.TextContent);
                Assert.AreEqual($"{path}&services=1&page=2", document.QuerySelector("main nav a")?.GetAttribute("href"));
            }
            using (var page = await admin.GetAsync(focused, token))
            {
                page.EnsureSuccessStatusCode();
                var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
                Assert.AreEqual($"/services/{service:D}?group={group:D}#instances-heading", document.QuerySelector("main a.scope-back")?.GetAttribute("href"));
                Assert.IsNull(document.QuerySelector("#instance-per-service"));
                Assert.Contains("Orders", document.QuerySelector(".instance-management")!.TextContent);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
                var row = document.QuerySelectorAll("tr").Single(x => x.TextContent.Contains("node-1", StringComparison.Ordinal));
                Assert.Contains("異常", row.TextContent);
                var fields = await HiddenFields(page, "instance-policy", token);
                fields["PolicyForm.PerService"] = "20";
                fields["PolicyForm.Total"] = "500";
                using var saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
                Assert.AreEqual(20, observation.Policy.PerService);
                Assert.AreEqual(500, observation.Policy.Total);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "instance-action", token);
                fields["InstanceForm.Id"] = instance.ToString("D");
                fields[$"confirm-{instance:N}"] = "true";
                using var retired = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, retired.StatusCode);
                Assert.IsTrue(observation.Retired);
            }
            async Task ChangeServiceAsync(bool archive)
            {
                using var page = await admin.GetAsync(path, token);
                var fields = await HiddenFields(page, "service-collection", token);
                fields[archive ? "ServiceForm.ArchiveId" : "ServiceForm.Id"] = service.ToString("D");
                fields[$"{(archive ? "archive" : "service")}-confirm-{service:N}"] = "true";
                using var response = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }
            await ChangeServiceAsync(false);
            Assert.IsTrue(resources.Stopped);
            await ChangeServiceAsync(false);
            Assert.IsFalse(resources.Stopped);
            await ChangeServiceAsync(true);
            Assert.IsTrue(resources.Archived);
            await ChangeServiceAsync(true);
            Assert.IsFalse(resources.Archived);
            Assert.IsTrue(resources.Stopped);
            string scopedPath = path + $"&returnToService=true&group={group:D}";
            using HttpResponseMessage beforeDelete = await admin.GetAsync(scopedPath, token);
            Dictionary<string, string> deleteFields = await HiddenFields(beforeDelete, "instance-action", token);
            deleteFields["InstanceForm.DeleteId"] = instance.ToString("D");
            deleteFields[$"confirm-{instance:N}"] = "true";
            using HttpResponseMessage unconfirmed = await admin.PostAsync(scopedPath, new FormUrlEncodedContent(deleteFields), token);
            Assert.IsFalse(observation.Deleted);
            deleteFields[$"delete-confirm-{instance:N}"] = "true";
            using HttpResponseMessage readerDelete = await reader.PostAsync(scopedPath, new FormUrlEncodedContent(deleteFields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, readerDelete.StatusCode);
            Assert.Contains("/account/access-denied", readerDelete.Headers.Location!.OriginalString);
            Dictionary<string, string> missingToken = new(deleteFields);
            Assert.IsTrue(missingToken.Remove("__RequestVerificationToken"));
            using HttpResponseMessage invalidDelete = await admin.PostAsync(scopedPath, new FormUrlEncodedContent(missingToken), token);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalidDelete.StatusCode);
            Assert.IsFalse(observation.Deleted);
            using HttpResponseMessage deletion = await admin.PostAsync(scopedPath, new FormUrlEncodedContent(deleteFields), token);
            Assert.AreEqual(HttpStatusCode.OK, deletion.StatusCode);
            Assert.IsTrue(observation.Deleted);
            AngleSharp.Dom.IDocument documentAfterDelete = await new HtmlParser().ParseDocumentAsync(await deletion.Content.ReadAsStringAsync(token), token);
            Assert.Contains("node-1", documentAfterDelete.QuerySelector("[role=status]")!.TextContent);
            Assert.IsEmpty(documentAfterDelete.QuerySelectorAll("tbody tr"));
            Assert.Contains(group.ToString("D"), documentAfterDelete.QuerySelector(".scope-back")!.GetAttribute("href")!);
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> HiddenFields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class ServicesHandler(Guid service) : HttpMessageHandler
    {
        private int version;
        public bool Stopped { get; private set; }
        public bool Archived { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var summary = new ManagedServiceSummary(service, "Orders", "prod", Guid.CreateVersion7(),
                    Stopped ? DateTimeOffset.UtcNow : null, version.ToString(System.Globalization.CultureInfo.InvariantCulture), ArchivedAt: Archived ? DateTimeOffset.UtcNow : null);
                if (request.RequestUri!.AbsolutePath == $"/internal/v1/application-services/{service:D}")
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(summary) };
                Assert.AreEqual("/internal/v1/application-services", request.RequestUri!.AbsolutePath);
                ManagedServiceSummary[] page = request.RequestUri.Query == "?page=2" ? [] : [summary];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(page) };
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual($"/internal/v1/application-services/{service:D}/state", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreEqual(version.ToString(System.Globalization.CultureInfo.InvariantCulture), body.GetProperty("version").GetString());
            switch (body.GetProperty("action").GetString())
            {
                case "stop": Stopped = true; break;
                case "resume": Stopped = false; break;
                case "archive": Archived = true; Stopped = true; break;
                case "restore": Archived = false; break;
                default: throw new InvalidOperationException("Unexpected service action.");
            }
            version++;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(ApplicationStateChangeStatus.Updated) };
        }
    }
    private sealed class InstanceHandler(Guid service, Guid instance) : HttpMessageHandler
    {
        public InstancePolicySnapshot Policy { get; private set; } = new(10, 200, "policy-version");
        public bool Retired { get; private set; }
        public bool Deleted { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/policy", StringComparison.Ordinal))
            {
                Assert.AreEqual("/internal/v1/instance-admin/policy", path);
                return Json(Policy);
            }
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual($"/internal/v1/instance-admin/services/{service:D}", path);
                if (Deleted) return Json(Array.Empty<ServiceInstanceSummary>());
                return Json(new[] { new ServiceInstanceSummary(instance, service, "node-1", DateTimeOffset.UtcNow, Retired ? DateTimeOffset.UtcNow : null, "instance-version", ServiceHealthState.Unhealthy) });
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            if (request.Method == HttpMethod.Post && path == $"/internal/v1/instance-admin/services/{service:D}/instances/{instance:D}/delete")
            {
                Assert.AreEqual("instance-version", body.GetProperty("version").GetString());
                Assert.AreEqual(7, body.GetProperty("actorId").GetGuid().Version);
                Deleted = true;
                return Json(InstanceChangeStatus.Updated);
            }
            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual("/internal/v1/instance-admin/policy", path);
                var input = body.GetProperty("input");
                Assert.AreEqual("policy-version", input.GetProperty("version").GetString());
                Policy = new(input.GetProperty("perService").GetInt32(), input.GetProperty("total").GetInt32(), "policy-version-2");
                return Json(Policy);
            }
            Assert.AreEqual($"/internal/v1/instance-admin/{instance:D}", path);
            Assert.AreEqual("instance-version", body.GetProperty("version").GetString());
            Retired = body.GetProperty("retired").GetBoolean();
            return Json(InstanceChangeStatus.Updated);
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
