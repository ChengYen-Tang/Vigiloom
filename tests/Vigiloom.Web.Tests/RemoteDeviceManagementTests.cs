extern alias IdentityHost;
extern alias ResourcesHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Publishing;
using ResourcesHost::Vigiloom.Resources.Application;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Authentication;
using Microsoft.Data.SqlClient;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigiloom.Web.Devices;
using Vigiloom.Web.Groups;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteDeviceManagementTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WebUsesIndependentResourceServiceForDeviceChanges()
    {
        string? temporal = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(temporal)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL for the Temporal integration test.");
        string suffix = Guid.CreateVersion7().ToString("N");
        string networkQueue = "vigiloom-test-network-" + suffix;
        string agentQueue = "vigiloom-test-agent-" + suffix;
        string auditQueue = "vigiloom-test-audit-" + suffix;
        string observabilityQueue = "vigiloom-test-observation-" + suffix;
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (webDb, outerToken) =>
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourceDb, token) =>
            {
                using IdentityTestService identity = await IdentityTestService.StartAsync(webDb.ConnectionString, token);
                DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(resourceDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
                await using (ResourcesDbContext db = new(options)) await db.Database.MigrateAsync(token);
                DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourceDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
                Guid existingSourceId = Guid.CreateVersion7();
                ApplicationCandidate candidate = new(existingSourceId, "orders", "production", "Orders", "", DateTimeOffset.UtcNow);
                ApplicationService application = new(candidate, DateTimeOffset.UtcNow);
                await using (ResourcesDbContext db = new(options)) { db.ApplicationServices.Add(application); await db.SaveChangesAsync(token); }
                ClaimsPrincipal circuitPrincipal = new(new ClaimsIdentity());
                using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Development");
                    builder.UseSetting("ConnectionStrings:Resources", resourceDb.ConnectionString);
                    builder.UseSetting("Temporal:Address", temporal);
                    builder.UseSetting("Work:NetworkQueue", networkQueue);
                    builder.UseSetting("Work:AgentQueue", agentQueue);
                    builder.UseSetting("Work:AuditQueue", auditQueue);
                    builder.UseSetting("Work:ObservabilityQueue", observabilityQueue);
                    builder.ConfigureTestServices(services =>
                    {
                        services.RemoveAll<IApplicationSourceVerifier>();
                        services.AddSingleton<IApplicationSourceVerifier>(new ActiveSources());
                    });
                });
                using WebApplicationFactory<Program> webHost = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("Services:Resources:Url", "http://resources");
                    builder.UseSetting("Services:Identity:Url", identity.Address);
                    builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                    builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                    builder.UseSetting("Hangfire:Enabled", "false");
                    builder.UseSetting("Temporal:Address", temporal);
                    builder.UseSetting("Work:ObservabilityQueue", observabilityQueue);
                    builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Temporal:Address"] = temporal,
                        ["Services:Resources:Url"] = "http://resources",
                        ["Work:ObservabilityQueue"] = observabilityQueue
                    }));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteDeviceManagement))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteGroupManagement))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteServiceMembership))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemotePublicReader))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemotePublicationManagement))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteApplicationManagement))
                        .ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler()));
                    builder.ConfigureTestServices(services => services.AddScoped<AuthenticationStateProvider>(_ => new TestCircuitAuthentication(() => circuitPrincipal)));
                });
                try
                {
                await using AsyncServiceScope scope = webHost.Services.CreateAsyncScope();
                await using AsyncServiceScope identityScope = identity.Services.CreateAsyncScope();
                UserManager<Account>? users = identityScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                SignInManager<Account> signIn = identityScope.ServiceProvider.GetRequiredService<SignInManager<Account>>();
                Account administratorAccount = (await users.FindByNameAsync("admin"))!;
                circuitPrincipal = await signIn.CreateUserPrincipalAsync(administratorAccount);
                ((ClaimsIdentity)circuitPrincipal.Identity!).AddClaim(new Claim(SessionLifetime.ExpirationClaim,
                    DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                IDeviceManagement? devices = scope.ServiceProvider.GetRequiredService<IDeviceManagement>();
                Assert.IsInstanceOfType<RemoteDeviceManagement>(devices);
                DeviceResult? result = await devices.CreateAsync(new DeviceInput("Remote", "remote.example", [], true), Guid.CreateVersion7(), token);
                Assert.AreEqual(DeviceResultStatus.Success, result.Status);
                Guid id = result.Device!.Id;
                Assert.AreEqual("Remote", (await devices.GetAsync(id, token))?.Name);
                Assert.HasCount(1, await devices.FindAddressMatchesAsync(new[] { "remote.example" }, null, token));
                DeviceResult updated = await devices.UpdateAsync(id, new DeviceInput("Renamed", "changed.example", [], true, Version: result.Device.Version), Guid.CreateVersion7(), token);
                Assert.AreEqual(DeviceResultStatus.Success, updated.Status);
                Assert.AreEqual("changed.example", (await devices.GetAsync(id, token))?.Address);
                IGroupManagement? groups = scope.ServiceProvider.GetRequiredService<IGroupManagement>();
                Assert.IsInstanceOfType<RemoteGroupManagement>(groups);
                GroupResult? group = await groups.CreateAsync(new GroupInput("Remote group", null), Guid.CreateVersion7(), token);
                Assert.AreEqual(GroupResultStatus.Success, group.Status);
                GroupResult membership = await groups.ChangeMembersAsync(group.Group!.Id,
                    new GroupMembershipChange(group.Group.Version, [id], []), Guid.CreateVersion7(), token);
                Assert.AreEqual(GroupResultStatus.Success, membership.Status);
                Assert.HasCount(1, (await groups.ListForDeviceAsync(id, 1, token)).Items);
                Assert.HasCount(1, (await groups.ListDevicesAsync(group.Group.Id, false, true, null, 1, token)).Items);
                await using (ResourcesDbContext db = new(options))
                {
                    (await db.Groups.SingleAsync(x => x.Id == group.Group.Id, token)).SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
                    await db.SaveChangesAsync(token);
                }
                using HttpClient anonymous = PingTestSite.Client(webHost);
                using HttpClient administrator = PingTestSite.Client(webHost);
                using HttpClient reader = PingTestSite.Client(webHost);
                await PingTestSite.LoginAsync(administrator, "admin", token);
                await PingTestSite.LoginAsync(reader, "reader", token);
                using (HttpResponseMessage denied = await reader.GetAsync($"/api/v1/admin/publications/devices/{id:D}", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
                using (HttpResponseMessage denied = await anonymous.GetAsync($"/api/v1/admin/publications/devices/{id:D}", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                string? csrf = (await administrator.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/session/antiforgery", token)).GetProperty("requestToken").GetString();
                PublicationTemplateItem template;
                using (HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/admin/publications/templates")
                    { Content = JsonContent.Create(new CreatePublicationTemplate("Public router template", true, false)) })
                {
                    request.Headers.Add("RequestVerificationToken", csrf);
                    using HttpResponseMessage response = await administrator.SendAsync(request, token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    template = (await response.Content.ReadFromJsonAsync<PublicationTemplateItem>(cancellationToken: token))!;
                }
                using (HttpRequestMessage request = new(HttpMethod.Put, $"/api/v1/admin/publications/templates/{template.Id:D}/default")
                    { Content = JsonContent.Create(new SetDefaultPublicationTemplate(template.Version)) })
                {
                    request.Headers.Add("RequestVerificationToken", csrf);
                    using HttpResponseMessage response = await administrator.SendAsync(request, token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    template = (await response.Content.ReadFromJsonAsync<PublicationTemplateItem>(cancellationToken: token))!;
                    Assert.IsTrue(template.IsDefault);
                }
                System.Text.Json.JsonElement responseBody = await administrator.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/admin/publications/devices/{id:D}", token);
                Assert.IsFalse(responseBody.TryGetProperty("displayName", out _));
                PublicationSettings? settings = await administrator.GetFromJsonAsync<PublicationSettings>($"/api/v1/admin/publications/devices/{id:D}", token);
                Assert.IsNotNull(settings);
                using (HttpRequestMessage request = new(HttpMethod.Put, $"/api/v1/admin/publications/devices/{id:D}")
                    { Content = JsonContent.Create(new PublicationChange(true, PublicationPolicy.TemplateVersion, settings.Version, template.Id, template.Version)) })
                {
                    request.Headers.Add("RequestVerificationToken", csrf);
                    using HttpResponseMessage response = await administrator.SendAsync(request, token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                settings = await administrator.GetFromJsonAsync<PublicationSettings>($"/api/v1/admin/publications/devices/{id:D}", token);
                IPublicationClient serverClient = scope.ServiceProvider.GetRequiredService<IPublicationClient>();
                Assert.AreEqual(template.Id, (await serverClient.DefaultTemplateAsync(token))?.Id);
                Assert.AreEqual(settings!.Version, (await serverClient.GetAsync("devices", id, token))?.Version);
                PublicationSaveResult serverSave = await serverClient.SaveAsync("devices", id,
                    new PublicationChange(true, PublicationPolicy.TemplateVersion, settings.Version, template.Id, template.Version), token);
                Assert.AreEqual(PublicationSaveStatus.Updated, serverSave.Status);
                Assert.AreEqual(settings.Version, serverSave.Settings?.Version);
                settings = serverSave.Settings;
                using (HttpRequestMessage request = new(HttpMethod.Put, $"/api/v1/admin/publications/devices/{id:D}")
                    { Content = JsonContent.Create(new PublicationChange(false, null, settings!.Version)) })
                {
                    request.Headers.Add("RequestVerificationToken", csrf);
                    using HttpResponseMessage response = await administrator.SendAsync(request, token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                IServiceMembership services = scope.ServiceProvider.GetRequiredService<IServiceMembership>();
                Assert.IsInstanceOfType<RemoteServiceMembership>(services);
                GroupResult serviceMembership = await services.ChangeAsync(group.Group.Id,
                    new GroupMembershipChange((await groups.GetAsync(group.Group.Id, token))!.Version, [application.Id], []), Guid.CreateVersion7(), token);
                Assert.AreEqual(GroupResultStatus.Success, serviceMembership.Status);
                Assert.HasCount(1, (await services.ListAsync(group.Group.Id, false, true, null, 1, token)).Items);
                Assert.HasCount(1, (await services.ListGroupsAsync(application.Id, 1, token)).Items);
                IApplicationManagement applications = scope.ServiceProvider.GetRequiredService<IApplicationManagement>();
                Assert.IsInstanceOfType<RemoteApplicationManagement>(applications);
                Contracts.Services.ManagedServiceSummary listed = (await applications.ListServicesAsync(1, token)).Single(s => s.Id == application.Id);
                Assert.AreEqual("Orders", listed.Name);
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await applications.SetArchivedAsync(application.Id, listed.Version, true, Guid.CreateVersion7(), token));
                Contracts.Services.ManagedServiceSummary? archivedApplication = await applications.GetServiceAsync(application.Id, token);
                Assert.IsNotNull(archivedApplication?.ArchivedAt);
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await applications.SetArchivedAsync(application.Id, archivedApplication!.Version, false, Guid.CreateVersion7(), token));
                Contracts.Services.ManagedServiceSummary? restoredApplication = await applications.GetServiceAsync(application.Id, token);
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await applications.SetStoppedAsync(application.Id, restoredApplication!.Version, false, Guid.CreateVersion7(), token));
                Contracts.Services.ManagedServiceSummary? runningApplication = await applications.GetServiceAsync(application.Id, token);
                using (HttpClient resourceClient = resources.CreateClient())
                using (HttpResponseMessage response = await resourceClient.PostAsJsonAsync($"/internal/v1/application-services/{application.Id:D}/state",
                    new ApplicationStateChange(runningApplication!.Version, "stop", Guid.CreateVersion7()), token))
                {
                    response.EnsureSuccessStatusCode();
                    Assert.AreEqual(ApplicationStateChangeStatus.Updated, await response.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token));
                }
                DeviceResult archived = await devices.SetArchivedAsync(id, true, (await devices.GetAsync(id, token))!.Version, Guid.CreateVersion7(), token);
                Assert.AreEqual(DeviceResultStatus.Success, archived.Status);
                Assert.IsTrue((await devices.GetAsync(id, token))!.Archived);
                await using (ResourcesDbContext db = new(options)) Assert.IsTrue(await db.Devices.AnyAsync(x => x.Id == id, token));
                }
                finally
                {
                    webHost.Dispose();
                    resources.Dispose();
                    await CleanupWorkAsync(resourceDb.ConnectionString, temporal!);
                }
            }, outerToken), TestContext.CancellationToken);
        }

    }

    private sealed class ActiveSources : IApplicationSourceVerifier
    {
        public Task<ApplicationSourceStatus> GetAsync(Guid sourceId, CancellationToken token) => Task.FromResult(new ApplicationSourceStatus(true, "Receiver"));
    }

    private static async Task CleanupWorkAsync(string connectionString, string address)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        List<Guid> ids = new();
        await using (SqlConnection connection = new(connectionString))
        {
            await connection.OpenAsync(timeout.Token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT MessageId FROM scheduling.Outbox WHERE MessageType = @type";
            command.Parameters.AddWithValue("@type", "temporal.service-work");
            await using SqlDataReader reader = await command.ExecuteReaderAsync(timeout.Token);
            while (await reader.ReadAsync(timeout.Token)) ids.Add(reader.GetGuid(0));
        }
        TemporalClient client = await TemporalClient.ConnectAsync(new TemporalClientConnectOptions(address));
        foreach (Guid id in ids)
        {
            try
            {
                await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                {
                    Namespace = "default",
                    WorkflowExecution = new() { WorkflowId = id.ToString("D") }
                }, new RpcOptions { CancellationToken = timeout.Token });
            }
            catch (RpcException error) when (error.Code == RpcException.StatusCode.NotFound) { }
        }
    }

    private sealed class TestCircuitAuthentication(Func<ClaimsPrincipal> principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal()));
    }
}
