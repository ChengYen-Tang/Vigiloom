using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;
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
    public Task AdministratorCanSetPolicyAndRetireInstanceThroughApi() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid service = Guid.CreateVersion7(); Guid instance = Guid.CreateVersion7();
            InstanceHandler observation = new(service, instance);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<InstanceManagement>()
                    .ConfigurePrimaryHttpMessageHandler(() => observation));
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string policyPath = "/api/v1/service-instances/policy";
            InstancePolicyInput input = new(20, 500, "policy-version");
            using (HttpResponseMessage denied = await reader.PutAsJsonAsync(policyPath, input, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await admin.PutAsJsonAsync(policyPath, input, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            await CookieApi.UseAntiforgeryAsync(admin, token);

            using (HttpResponseMessage saved = await admin.PutAsJsonAsync(policyPath, input, token))
                saved.EnsureSuccessStatusCode();
            Assert.AreEqual(20, observation.Policy.PerService);
            Assert.AreEqual(500, observation.Policy.Total);

            using (HttpResponseMessage list = await admin.GetAsync($"/api/v1/service-instances/services/{service:D}", token))
            {
                list.EnsureSuccessStatusCode();
                ServiceInstanceSummary[]? instances = await list.Content.ReadFromJsonAsync<ServiceInstanceSummary[]>(token);
                Assert.IsNotNull(instances);
                Assert.AreEqual(instance, Assert.ContainsSingle(instances).Id);
            }

            using (HttpResponseMessage response = await admin.PostAsJsonAsync($"/api/v1/service-instances/{instance:D}/retire", new ServiceInstanceUpdate("instance-version"), token))
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            Assert.IsTrue(observation.Retired);
            using (HttpResponseMessage response = await admin.PostAsJsonAsync($"/api/v1/service-instances/{instance:D}/restore", new ServiceInstanceUpdate("instance-version"), token))
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            Assert.IsFalse(observation.Retired);
        }, context.CancellationToken);

    private sealed class InstanceHandler(Guid service, Guid instance) : HttpMessageHandler
    {
        public InstancePolicySnapshot Policy { get; private set; } = new(10, 200, "policy-version");
        public bool Retired { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/policy", StringComparison.Ordinal))
            {
                Assert.AreEqual("/internal/v1/instance-admin/policy", path);
                return Json(Policy);
            }
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual($"/internal/v1/instance-admin/services/{service:D}", path);
                return Json(new[] { new ServiceInstanceSummary(instance, service, "node-1", DateTimeOffset.UtcNow, Retired ? DateTimeOffset.UtcNow : null, "instance-version", ServiceHealthState.Unhealthy) });
            }
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual("/internal/v1/instance-admin/policy", path);
                JsonElement input = body.GetProperty("input");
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
