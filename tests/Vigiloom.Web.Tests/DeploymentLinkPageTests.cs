using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DeploymentLinkPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanCreateAndEndRelationship() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var service = Guid.CreateVersion7(); var device = Guid.CreateVersion7(); var instance = Guid.CreateVersion7();
            var links = new Links(service, device, instance);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDeploymentLinks>(); services.AddSingleton<IDeploymentLinks>(links);
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeviceHandler(device));
                    services.AddHttpClient<RemoteApplicationManagement>().ConfigurePrimaryHttpMessageHandler(() => new ServiceHandler(service));
                    services.AddHttpClient<InstanceManagement>().ConfigurePrimaryHttpMessageHandler(() => new InstanceHandler(service, instance));
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            using var anonymous = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            var api = $"/api/v1/service-details/{service:D}/deployments";
            var input = new CreateDeploymentLink(device, instance, "Verified deployment");
            using (var denied = await anonymous.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (var denied = await reader.PostAsJsonAsync(api, input, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await admin.PostAsJsonAsync(api, input, token)) Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            using (var csrf = await admin.GetAsync("/api/v1/session/antiforgery", token))
            {
                var body = await csrf.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                admin.DefaultRequestHeaders.Add("RequestVerificationToken", body.GetProperty("requestToken").GetString());
            }
            using (var created = await admin.PostAsJsonAsync(api, input, token)) Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            using (var ended = await admin.PostAsJsonAsync($"{api}/{links.Id:D}/end", new EndDeploymentLink("version"), token)) Assert.AreEqual(HttpStatusCode.NoContent, ended.StatusCode);
            admin.DefaultRequestHeaders.Remove("RequestVerificationToken");
            var path = $"/settings/service-deployments?service={service:D}";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "deployment-create", token);
                fields["CreateForm.DeviceId"] = device.ToString("D"); fields["CreateForm.InstanceId"] = instance.ToString("D");
                fields["CreateForm.Evidence"] = "Verified deployment";
                using var created = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.Contains("部署關聯已建立", WebUtility.HtmlDecode(await created.Content.ReadAsStringAsync(token)));
                Assert.IsTrue(links.Exists);
                Assert.AreEqual("Verified deployment", links.Evidence);
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await HiddenFields(page, "deployment-end", token);
                fields["EndForm.Selection"] = $"{links.Id:D}|version";
                using var ended = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.Contains("部署關聯已結束", WebUtility.HtmlDecode(await ended.Content.ReadAsStringAsync(token)));
                Assert.IsFalse(links.Exists);
            }
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> HiddenFields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    internal sealed class Links(Guid service, Guid device, Guid instance) : IDeploymentLinks
    {
        public Guid Id { get; } = Guid.CreateVersion7();
        public bool Exists { get; private set; }
        private string evidence = "Verified deployment";
        public string Evidence => evidence;
        public Task<DeploymentLinkPage?> ListAsync(Guid id, int page, CancellationToken token) => Task.FromResult<DeploymentLinkPage?>(new(
            Exists ? [new(Id, device, "Host", instance, "node-1", evidence, DateTimeOffset.UtcNow, "version", false, false, false, false)] : [], false));
        public Task<DeploymentLinkResult> CreateAsync(Guid id, CreateDeploymentLink input, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(service, id); Assert.AreEqual(device, input.DeviceId); Assert.AreEqual(instance, input.ServiceInstanceId);
            Assert.AreNotEqual(Guid.Empty, actor);
            evidence = input.Evidence; Exists = true; return Task.FromResult(new DeploymentLinkResult(DeploymentLinkStatus.Saved, Id));
        }
        public Task<DeploymentLinkStatus> EndAsync(Guid serviceId, Guid id, EndDeploymentLink input, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(service, serviceId); Assert.AreEqual(Id, id); Assert.AreEqual("version", input.Version); Assert.AreNotEqual(Guid.Empty, actor);
            Exists = false; return Task.FromResult(DeploymentLinkStatus.Saved);
        }
    }
    internal sealed class DeviceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DevicePage([new(id, "Host", "host.example", [], true, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "version")], 1, 50, 1)) });
    }
    internal sealed class ServiceHandler(Guid id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ManagedServiceSummary service = new(id, "Orders", "prod", Guid.CreateVersion7(), null, "version");
            JsonContent body = request.RequestUri?.AbsolutePath == "/internal/v1/application-services"
                ? JsonContent.Create(new[] { service })
                : JsonContent.Create(service);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }
    internal sealed class InstanceHandler(Guid service, Guid instance) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new ServiceInstanceSummary(instance, service, "node-1", DateTimeOffset.UtcNow, null, "version") }) });
    }
}
