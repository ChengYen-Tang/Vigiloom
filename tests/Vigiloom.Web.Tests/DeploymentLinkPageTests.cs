using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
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
    public Task AdministratorCanCreateAndEndRelationshipThroughApi() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid service = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7(); Guid instance = Guid.CreateVersion7();
            Links links = new(service, device, instance);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient anonymous = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string api = $"/api/v1/service-details/{service:D}/deployments";
            CreateDeploymentLink input = new(device, instance, "Verified deployment");
            using (HttpResponseMessage denied = await anonymous.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.PostAsJsonAsync(api, input, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await admin.PostAsJsonAsync(api, input, token)) Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            await CookieApi.UseAntiforgeryAsync(admin, token);
            using (HttpResponseMessage created = await admin.PostAsJsonAsync(api, input, token))
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            Assert.IsTrue(links.Exists);
            Assert.AreEqual("Verified deployment", links.Evidence);
            using (HttpResponseMessage ended = await admin.PostAsJsonAsync($"{api}/{links.Id:D}/end", new EndDeploymentLink("version"), token))
                Assert.AreEqual(HttpStatusCode.NoContent, ended.StatusCode);
            Assert.IsFalse(links.Exists);
        }, context.CancellationToken);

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
