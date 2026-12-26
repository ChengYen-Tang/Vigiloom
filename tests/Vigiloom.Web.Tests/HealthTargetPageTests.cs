using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Clients.Resources;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HealthTargetPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanConfigureNetworkAndHealthTargetThroughApi() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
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

    [TestMethod]
    public Task OnlyAdministratorsCanConfirmApplicationDeletion() => IdentityCases.ExecuteAsync(async (identity, token) =>
    {
        Guid serviceId = Guid.CreateVersion7();
        Applications applications = new(serviceId);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IApplicationManagement>(applications);
                services.AddHttpClient(nameof(RemoteServiceMembership)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Get));
                services.AddHttpClient(nameof(RemoteGroupManagement)).ConfigurePrimaryHttpMessageHandler(() => new OfflineDependency(HttpMethod.Get));
            });
        });
        using HttpClient reader = PingTestSite.Client(web);
        using HttpClient admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        string url = $"/services?manage={serviceId:D}&delete=true";
        Assert.DoesNotContain("application-actions", await reader.GetStringAsync(url, token));
        using AngleSharp.Html.Dom.IHtmlDocument page = await new AngleSharp.Html.Parser.HtmlParser()
            .ParseDocumentAsync(await admin.GetStringAsync(url, token), token);
        AngleSharp.Dom.IElement form = page.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name=confirm]") is not null);
        Dictionary<string, string> fields = form.QuerySelectorAll("input[type=hidden][name]")
            .ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
        fields["operation"] = "delete";
        using HttpResponseMessage unconfirmed = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token);
        Assert.AreEqual(HttpStatusCode.OK, unconfirmed.StatusCode);
        Assert.IsNull(applications.Deleted);
        fields["confirm"] = "yes";
        using HttpResponseMessage confirmed = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token);
        Assert.AreEqual(HttpStatusCode.Redirect, confirmed.StatusCode);
        Assert.AreEqual(serviceId, applications.Deleted);
    }, context.CancellationToken);

    private sealed class Applications(Guid id) : IApplicationManagement
    {
        private ManagedServiceSummary Item => new(id, "Orders", "prod", null, "v1");
        public Task<IReadOnlyList<ManagedServiceSummary>> ListServicesAsync(int page, CancellationToken token) => Task.FromResult<IReadOnlyList<ManagedServiceSummary>>([Item]);
        public Task<ManagedServiceSummary?> GetServiceAsync(Guid requested, CancellationToken token) => Task.FromResult<ManagedServiceSummary?>(requested == id ? Item : null);
        public Task<ApplicationStateChangeStatus> SetStoppedAsync(Guid id, string version, bool stopped, Guid actor, CancellationToken token) => throw new NotSupportedException();
        public Guid? Deleted { get; private set; }
        public Task<ApplicationStateChangeStatus> DeleteAsync(Guid id, string version, Guid actor, CancellationToken token)
        {
            Assert.AreEqual(Item.Version, version);
            Assert.AreNotEqual(Guid.Empty, actor);
            Deleted = id;
            return Task.FromResult(ApplicationStateChangeStatus.Updated);
        }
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
