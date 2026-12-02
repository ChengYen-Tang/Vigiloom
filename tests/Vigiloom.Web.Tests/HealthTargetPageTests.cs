using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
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
    public Task AdministratorCanConfigureNetworkAndHealthTarget() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var serviceId = Guid.CreateVersion7();
        var state = new Observation(serviceId);
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
        using var anonymous = PingTestSite.Client(web);
        using var reader = PingTestSite.Client(web);
        using var admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        var url = $"/settings/service-health?service={serviceId:D}";
        using (var denied = await anonymous.GetAsync(url, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
        using (var denied = await reader.GetAsync(url, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
        using (var denied = await admin.PutAsJsonAsync("/api/v1/service-health/networks/", new HealthNetworkPolicyInput(["10.0.0.0/8"], "v1"), token))
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        async Task<Dictionary<string, string>> Form(string name)
        {
            using var response = await admin.GetAsync(url, token);
            var doc = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            var form = doc.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
            return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
        }
        var networks = await Form("health-networks");
        networks["NetworkForm.Text"] = "10.0.0.0/8";
        using (var saved = await admin.PostAsync(url, new FormUrlEncodedContent(networks), token))
            Assert.Contains("網段設定已儲存", WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token)));
        Assert.Contains("10.0.0.0/8", state.Networks);
        var target = await Form("health-target");
        target["TargetForm.Endpoint"] = "https://example.test/health";
        target["TargetForm.IntervalSeconds"] = "30";
        target["TargetForm.TimeoutSeconds"] = "5";
        target["TargetForm.FailureThreshold"] = "3";
        target["TargetForm.RecoveryThreshold"] = "2";
        target["TargetForm.Enabled"] = "true";
        using (var saved = await admin.PostAsync(url, new FormUrlEncodedContent(target), token))
            Assert.Contains("健康檢查設定已儲存", WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token)));
        Assert.AreEqual("https://example.test/health", state.Target?.Endpoint);
        Guid originGroup = Guid.CreateVersion7();
        string scopedUrl = $"{url}&returnToService=true&group={originGroup:D}";
        string detailUrl = $"/services/{serviceId:D}?group={originGroup:D}";
        using (HttpResponseMessage page = await admin.GetAsync(scopedUrl, token))
        {
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(detailUrl, document.QuerySelector("main.health-settings > a")?.GetAttribute("href"));
        }
        using (HttpResponseMessage saved = await admin.PostAsync(scopedUrl, new FormUrlEncodedContent(target), token))
        {
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.AreEqual(detailUrl, new Uri(admin.BaseAddress!, saved.Headers.Location!).PathAndQuery);
        }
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
            var path = request.RequestUri!.AbsolutePath;
            object value;
            if (path.EndsWith("/networks", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    var command = (await request.Content!.ReadFromJsonAsync<UpdateHealthNetworkCommand>(cancellationToken: token))!;
                    Assert.AreNotEqual(Guid.Empty, command.ActorId);
                    Networks = command.Input.Networks;
                }
                value = new HealthNetworkPolicySnapshot(Networks, 1, "v1");
            }
            else if (path.EndsWith("/targets", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    var command = (await request.Content!.ReadFromJsonAsync<CreateHealthTargetCommand>(cancellationToken: token))!;
                    Assert.AreEqual(serviceId, command.Input.ServiceId);
                    Assert.AreNotEqual(Guid.Empty, command.ActorId);
                    var input = command.Input.Settings;
                    Target = new(Guid.CreateVersion7(), serviceId, null, input.Endpoint, input.IntervalSeconds, input.TimeoutSeconds, input.FailureThreshold, input.RecoveryThreshold, input.Enabled, "v1");
                    value = new HealthTargetResult(HealthTargetStatus.Saved, Target);
                }
                else value = Target is null ? Array.Empty<HealthTargetSnapshot>() : new[] { Target };
            }
            else if (path.EndsWith("/observations", StringComparison.Ordinal)) value = Array.Empty<HealthCheckObservation>();
            else if (path.EndsWith("/lookup", StringComparison.Ordinal) || path.Contains("/instance-admin/services/", StringComparison.Ordinal)) value = Array.Empty<ServiceInstanceSummary>();
            else return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        }
    }
}
