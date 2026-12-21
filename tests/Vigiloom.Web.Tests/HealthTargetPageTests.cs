using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HealthTargetPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanConfigureNetworkAndHealthTargetThroughApi() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Guid serviceId = Guid.CreateVersion7();
        Observation state = new(serviceId);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Observability:Url", "http://observability");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApplicationManagement>(); services.AddSingleton<IApplicationManagement>(new Applications(serviceId));
                services.AddHttpClient<HealthAdmin>().ConfigurePrimaryHttpMessageHandler(() => state);
                services.AddHttpClient<InstanceManagement>().ConfigurePrimaryHttpMessageHandler(() => state);
            });
        });
        using HttpClient anonymous = PingTestSite.Client(web);
        using HttpClient reader = PingTestSite.Client(web);
        using HttpClient admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        const string networks = "/api/v1/service-health/networks";
        const string targets = "/api/v1/service-health/targets";
        HealthNetworkPolicyInput networkInput = new(["10.0.0.0/8"], "v1");
        using (HttpResponseMessage denied = await anonymous.GetAsync(networks, token))
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using (HttpResponseMessage denied = await reader.PutAsJsonAsync(networks, networkInput, token))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (HttpResponseMessage denied = await admin.PutAsJsonAsync(networks, networkInput, token))
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);

        await CookieApi.UseAntiforgeryAsync(admin, token);
        using (HttpResponseMessage saved = await admin.PutAsJsonAsync(networks, networkInput, token))
            saved.EnsureSuccessStatusCode();
        Assert.Contains("10.0.0.0/8", state.Networks);

        HealthTargetInput settings = new("https://example.test/health", 30, 5, 3, 2, true, "v1");
        using HttpResponseMessage created = await admin.PostAsJsonAsync(targets, new CreateHealthTargetInput(serviceId, null, settings), token);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(settings.Endpoint, state.Target?.Endpoint);
        Assert.AreEqual(serviceId, state.Target?.ServiceId);
    }, context.CancellationToken);

    private sealed class Applications(Guid id) : IApplicationManagement
    {
        private ManagedServiceSummary Item => new(id, "Orders", "prod", Guid.CreateVersion7(), null, "v1", "Source");
        public Task<IReadOnlyList<ManagedServiceSummary>> ListServicesAsync(int page, CancellationToken token) => Task.FromResult<IReadOnlyList<ManagedServiceSummary>>([Item]);
        public Task<ManagedServiceSummary?> GetServiceAsync(Guid requested, CancellationToken token) => Task.FromResult<ManagedServiceSummary?>(requested == id ? Item : null);
        public Task<ApplicationStateChangeStatus> SetStoppedAsync(Guid id, string version, bool stopped, Guid actor, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationStateChangeStatus> SetArchivedAsync(Guid id, string version, bool archived, Guid actor, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Observation(Guid serviceId) : HttpMessageHandler
    {
        public IReadOnlyList<string> Networks { get; private set; } = [];
        public HealthTargetSnapshot? Target { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            object value;
            if (path.EndsWith("/networks", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    UpdateHealthNetworkCommand command = (await request.Content!.ReadFromJsonAsync<UpdateHealthNetworkCommand>(cancellationToken: token))!;
                    Assert.AreNotEqual(Guid.Empty, command.ActorId);
                    Networks = command.Input.Networks;
                }
                value = new HealthNetworkPolicySnapshot(Networks, 1, "v1");
            }
            else if (path.EndsWith("/targets", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    CreateHealthTargetCommand command = (await request.Content!.ReadFromJsonAsync<CreateHealthTargetCommand>(cancellationToken: token))!;
                    Assert.AreEqual(serviceId, command.Input.ServiceId);
                    Assert.AreNotEqual(Guid.Empty, command.ActorId);
                    HealthTargetInput input = command.Input.Settings;
                    Target = new(Guid.CreateVersion7(), serviceId, null, input.Endpoint, input.IntervalSeconds, input.TimeoutSeconds, input.FailureThreshold, input.RecoveryThreshold, input.Enabled, "v1");
                    value = new HealthTargetResult(HealthTargetStatus.Saved, Target);
                }
                else value = Target is null ? Array.Empty<HealthTargetSnapshot>() : [Target];
            }
            else if (path.EndsWith("/observations", StringComparison.Ordinal)) value = Array.Empty<HealthCheckObservation>();
            else if (path.EndsWith("/lookup", StringComparison.Ordinal) || path.Contains("/instance-admin/services/", StringComparison.Ordinal)) value = Array.Empty<ServiceInstanceSummary>();
            else return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        }
    }
}
