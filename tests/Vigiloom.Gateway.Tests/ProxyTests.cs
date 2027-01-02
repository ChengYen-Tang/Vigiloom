using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Identity;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Vigiloom.Gateway.Tests;

[TestClass]
public sealed class ProxyTests
{
    [TestMethod]
    public async Task ReadinessIsServedByGatewayInsteadOfProxy()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        bool available = true;
        upstream.MapGet("/health/live", () => available ? Results.Ok() : Results.StatusCode(503));
        await upstream.StartAsync(TestContext.CancellationToken);
        string address = upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = address
            })));
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage response = await client.GetAsync("/health/ready", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("Healthy", await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
        available = false;
        Assert.AreEqual("Degraded", await client.GetStringAsync("/health/ready", TestContext.CancellationToken));
        available = true;
        Assert.AreEqual("Healthy", await client.GetStringAsync("/health/ready", TestContext.CancellationToken));
    }
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task RoutesAgentSecurityEndpointsToHostMonitoring()
    {
        await using WebApplication host = await StartUpstreamAsync("host-monitoring", TestContext.CancellationToken);
        await using WebApplication legacy = await StartUpstreamAsync("existing-agent", TestContext.CancellationToken);
        WebApplicationBuilder identityBuilder = WebApplication.CreateBuilder();
        identityBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = identityBuilder.Build();
        identity.MapGet("/api/v1/agent/identity", () => Results.Json(new { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7() }));
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web => web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(host),
            ["ReverseProxy:Clusters:agent:Destinations:agent:Address"] = Address(legacy),
            ["Vigiloom:Gateway:AgentIdentityAddress"] = Address(identity)
        })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (HttpResponseMessage denied = await client.GetAsync("/api/v1/agent/inventory/status", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-agent");
        foreach (string? path in new[] { "/api/v1/agent/inventory-settings", "/api/v1/agent/inventory/status?contract=5", "/api/v1/agent/integrity-settings",
                     $"/api/v1/agent/integrity-status/{Guid.CreateVersion7():D}", "/api/v1/agent/baseline-settings", "/api/v1/agent/yara-scans/next" })
            Assert.AreEqual("host-monitoring", await client.GetStringAsync(path, TestContext.CancellationToken));
        using (HttpResponseMessage batches = await client.PostAsync("/api/v1/agent/batches", null, TestContext.CancellationToken))
            Assert.AreEqual("host-monitoring", await batches.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/version-assignment", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/update/targets/manifest.json", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/update/packages/agent.zip", TestContext.CancellationToken));
    }
    [TestMethod]
    public async Task RoutesAgentMetricSettingsToHostAfterAuthentication()
    {
        await using WebApplication host = await StartUpstreamAsync("host-monitoring", TestContext.CancellationToken);
        WebApplicationBuilder identityBuilder = WebApplication.CreateBuilder();
        identityBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = identityBuilder.Build();
        identity.MapGet("/api/v1/agent/identity", () => Results.Json(new { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7() }));
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web => web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(host),
            ["ReverseProxy:Routes:agent-batches:ClusterId"] = "host-monitoring",
            ["Vigiloom:Gateway:AgentIdentityAddress"] = Address(identity)
        })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (HttpResponseMessage denied = await client.GetAsync("/api/v1/agent/metric-settings", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-agent");
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/metric-settings", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/log-settings", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/settings", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/queue-capacity", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync("/api/v1/agent/queue-session", TestContext.CancellationToken));
        foreach (string path in new[] { "/api/v1/agent/log-settings/channels", "/api/v1/agent/queue-session", "/api/v1/agent/heartbeat",
            "/api/v1/agent/update-results", "/api/v1/agent/batches", "/api/v1/agent/diagnostics", $"/api/v1/agent/diagnostics/{Guid.CreateVersion7()}" })
        {
            using HttpResponseMessage response = await client.PostAsync(path, null, TestContext.CancellationToken);
            Assert.AreEqual("host-monitoring", await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostAgentTransportAuthenticatesEachRequest(bool legacyIdentity)
    {
        await using WebApplication host = await StartUpstreamAsync("host-monitoring", TestContext.CancellationToken);
        WebApplicationBuilder identityBuilder = WebApplication.CreateBuilder();
        identityBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = identityBuilder.Build();
        Guid agentId = Guid.CreateVersion7();
        Guid secondAgentId = Guid.CreateVersion7();
        Guid deviceId = Guid.CreateVersion7();
        identity.MapGet("/api/v1/agent/identity", (HttpContext context) => context.Request.Headers.Authorization.ToString() switch
        {
            "Bearer valid-agent" => Results.Json(new { AgentId = agentId, DeviceId = deviceId }),
            "Bearer other-agent" => Results.Json(new { AgentId = secondAgentId, DeviceId = deviceId }),
            _ => Results.Unauthorized()
        });
        identity.MapPost("/internal/v1/agents/authenticate", (AgentCredentialCommand command, HttpContext context) =>
            context.Request.Headers.ContainsKey("Authorization") ? Results.BadRequest() : command.Credential switch
            {
                "valid-agent" => Results.Ok(new RegisteredAgentIdentity(agentId, deviceId, 0)),
                "other-agent" => Results.Ok(new RegisteredAgentIdentity(secondAgentId, deviceId, 0)),
                _ => Results.Unauthorized()
            });
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web => web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(host),
            [legacyIdentity ? "Vigiloom:Gateway:AgentIdentityAddress" : "Services:vigiloom-resources:http:0"] = Address(identity),
        })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (HttpResponseMessage internalCall = await client.PostAsJsonAsync("/internal/v1/agents/authenticate", new AgentCredentialCommand("valid-agent"), TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.NotFound, internalCall.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-agent");
        using (HttpResponseMessage invalid = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken)) Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-agent");
        using (HttpResponseMessage first = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken)) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        // Pass the former per-Agent window without exhausting concurrent slots.
        for (int i = 0; i < 120; i++)
        {
            using HttpResponseMessage next = await client.GetAsync("/api/v1/agent/inventory/status", TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "other-agent");
        using HttpResponseMessage other = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, other.StatusCode);
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AgentTransportLimitsConcurrencyBeforeAuthenticationAndReleasesPermit(bool batch)
    {
        CancellationToken token = TestContext.CancellationToken;
        await using WebApplication host = await StartUpstreamAsync("host-monitoring", token);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = builder.Build();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Guid agentId = Guid.CreateVersion7();
        Guid deviceId = Guid.CreateVersion7();
        identity.MapGet("/api/v1/agent/identity", async () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return Results.Json(new { AgentId = agentId, DeviceId = deviceId });
        });
        await identity.StartAsync(token);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web => web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(host),
            ["Vigiloom:Gateway:AgentIdentityAddress"] = Address(identity),
            ["Vigiloom:Agent:Transport:MaxConcurrentRequests"] = batch ? "2" : "1",
            ["Vigiloom:Agent:Transport:MaxConcurrentBatchRequests"] = "1",
            ["Vigiloom:Agent:Transport:MaxQueuedRequests"] = "0"
        })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-agent");
        string path = batch ? "/api/v1/agent/batches" : "/api/v1/agent/heartbeat";
        Task<HttpResponseMessage> first = client.PostAsync(path, null, token);
        HttpStatusCode? firstStatus = null;
        try
        {
            await entered.Task.WaitAsync(token);
            using HttpResponseMessage denied = await client.PostAsync(path, null, token);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, denied.StatusCode);
            Assert.AreEqual("5", denied.Headers.RetryAfter?.ToString());
            Assert.AreEqual(1, Volatile.Read(ref calls));
            if (batch)
            {
                using HttpResponseMessage heartbeat = await client.PostAsync("/api/v1/agent/heartbeat", null, token);
                Assert.AreEqual(HttpStatusCode.OK, heartbeat.StatusCode);
            }
        }
        finally
        {
            release.TrySetResult();
            using HttpResponseMessage completed = await first;
            firstStatus = completed.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.OK, firstStatus);
        using HttpResponseMessage next = await client.PostAsync(path, null, token);
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
    }
    [TestMethod]
    public async Task RoutesAgentChannelOverHttpAndHttps()
    {
        await using WebApplication host = await StartUpstreamAsync("host-monitoring", TestContext.CancellationToken);
        string address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = address
            })));
        using HttpClient https = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual("host-monitoring", await https.GetStringAsync("/api/v1/agent/channel", TestContext.CancellationToken));
        using HttpClient http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost") });
        Assert.AreEqual("host-monitoring", await http.GetStringAsync("/api/v1/agent/channel", TestContext.CancellationToken));
    }
    [TestMethod]
    public async Task RoutesNetworkReadsWithoutExposingInternalOrAdministrativeEndpoints()
    {
        await using WebApplication web = await StartUpstreamAsync("web", TestContext.CancellationToken);
        await using WebApplication network = await StartUpstreamAsync("network", TestContext.CancellationToken);
        await using WebApplication resources = await StartUpstreamAsync("resources", TestContext.CancellationToken);
        await using WebApplication hostMonitoring = await StartUpstreamAsync("host-monitoring", TestContext.CancellationToken);
        await using WebApplication operations = await StartUpstreamAsync("operations", TestContext.CancellationToken);
        await using WebApplication observability = await StartUpstreamAsync("observability", TestContext.CancellationToken);
        await using WebApplication security = await StartUpstreamAsync("security", TestContext.CancellationToken);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = builder.Build();
        identity.MapPost("/internal/identity/api-credentials/validate", () => Results.Json(new VerifiedApiCredentialResponse(Guid.CreateVersion7(), "read", false)));
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web),
                ["ReverseProxy:Clusters:network:Destinations:network:Address"] = Address(network),
                ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = Address(resources),
                ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(hostMonitoring),
                ["ReverseProxy:Clusters:operations:Destinations:operations:Address"] = Address(operations),
                ["ReverseProxy:Clusters:observability:Destinations:observability:Address"] = Address(observability),
                ["ReverseProxy:Clusters:security:Destinations:security:Address"] = Address(security),
                ["Services:Identity:Url"] = Address(identity)
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Guid id = Guid.CreateVersion7();
        JsonElement documents = await client.GetFromJsonAsync<JsonElement>("/openapi", TestContext.CancellationToken);
        Assert.Contains(item => item.GetProperty("document").GetString() == "/openapi/security.json", documents.EnumerateArray());
        Assert.Contains(item => item.GetProperty("document").GetString() == "/openapi/resources.json", documents.EnumerateArray());
        Assert.AreEqual("resources-doc", await client.GetStringAsync("/openapi/resources.json", TestContext.CancellationToken));
        Assert.AreEqual("network-doc", await client.GetStringAsync("/openapi/network.json", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring-doc", await client.GetStringAsync("/openapi/host.json", TestContext.CancellationToken));
        Assert.AreEqual("operations-doc", await client.GetStringAsync("/openapi/operations.json", TestContext.CancellationToken));
        Assert.AreEqual("observability-doc", await client.GetStringAsync("/openapi/observability.json", TestContext.CancellationToken));
        Assert.AreEqual("security-doc", await client.GetStringAsync("/openapi/security.json", TestContext.CancellationToken));
        Assert.AreEqual("network", await client.GetStringAsync($"/api/v1/public/devices/{id:D}/ping", TestContext.CancellationToken));
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/devices/{id:D}/ping", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_read");
        Assert.AreEqual("network", await client.GetStringAsync($"/api/v1/devices/{id:D}/ping", TestContext.CancellationToken));
        Assert.AreEqual("network", await client.GetStringAsync($"/api/v1/devices/{id:D}/ping/history", TestContext.CancellationToken));
        Assert.AreEqual("network", await client.GetStringAsync("/api/v1/speed-tests", TestContext.CancellationToken));
        Assert.AreEqual("resources", await client.GetStringAsync($"/api/v1/devices/{id:D}", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/agent-status", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/agent-settings-status", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/agent-queue-capacity-status", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/host-metrics", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/host-metrics/series", TestContext.CancellationToken));
        Assert.AreEqual("operations", await client.GetStringAsync($"/api/v1/devices/{id:D}/host-logs", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/inventory", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/inventory/changes", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/integrity", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/baseline", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/integrity/changes", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/integrity/settings-status", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/inventory-settings-status", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/vulnerabilities", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/sigma-detections", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/sigma-gaps", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/ioc-detections", TestContext.CancellationToken));
        Assert.AreEqual("security", await client.GetStringAsync($"/api/v1/devices/{id:D}/yara-scans", TestContext.CancellationToken));
        using (HttpResponseMessage response = await client.PostAsync($"/api/v1/devices/{id:D}/yara-scans", null, TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/agent-settings", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/agent-queue-capacity", TestContext.CancellationToken));
        Assert.AreEqual("host-monitoring", await client.GetStringAsync($"/api/v1/devices/{id:D}/host-metric-threshold", TestContext.CancellationToken));
        using (HttpResponseMessage response = await client.PutAsync($"/api/v1/devices/{id:D}/host-metric-threshold", null, TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/agent-management/settings/platform", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/agent-management/inventory-settings/platform", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/admin/intelligence/sources", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/admin/sigma/rules", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/agent-management/devices/{id:D}/integrity-scopes", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/agent-management/queue-capacity/platform", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/agent-management/metric-settings/platform", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/settings/ping", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.PostAsync($"/api/v1/speed-tests/{id:D}/cancel", null, TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/internal/v1/ping-targets", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
    [TestMethod]
    public async Task ForwardsPublicPathsAndRejectsInternalPaths()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        upstream.MapGet("/{**path}", (HttpContext context) => Results.Text(context.Request.Path + context.Request.QueryString));
        await upstream.StartAsync(TestContext.CancellationToken);
        string address = upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = address
            })));
        using HttpClient client = factory.CreateClient();
        Assert.AreEqual("/api/v1/public/devices?limit=5", await client.GetStringAsync("/api/v1/public/devices?limit=5", TestContext.CancellationToken));
        using HttpResponseMessage forbidden = await client.GetAsync("/internal/identity/sessions/validate", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, forbidden.StatusCode);
    }

    [TestMethod]
    public async Task ResolvesConfiguredServiceToMultipleEndpoints()
    {
        await using WebApplication first = await StartUpstreamAsync("first", TestContext.CancellationToken);
        await using WebApplication second = await StartUpstreamAsync("second", TestContext.CancellationToken);
        static string HostPort(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = "http://test-service/",
                ["Services:test-service:http:0"] = HostPort(first),
                ["Services:test-service:http:1"] = HostPort(second)
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        HashSet<string> seen = new();
        for (int attempt = 0; attempt < 40 && seen.Count < 2; attempt++)
            seen.Add(await client.GetStringAsync("/status", TestContext.CancellationToken));
        Assert.AreSequenceEqual(new[] { "first", "second" }, seen.ToArray(), SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task KeepsWebSessionOnTheSameDiscoveredEndpoint()
    {
        await using WebApplication first = await StartUpstreamAsync("first", TestContext.CancellationToken);
        await using WebApplication second = await StartUpstreamAsync("second", TestContext.CancellationToken);
        static string HostPort(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = "http://test-service/",
                ["Services:test-service:http:0"] = HostPort(first),
                ["Services:test-service:http:1"] = HostPort(second)
            })));
        using HttpClient client = factory.CreateClient();
        string selected = await client.GetStringAsync("/status", TestContext.CancellationToken);
        for (int attempt = 0; attempt < 20; attempt++)
            Assert.AreEqual(selected, await client.GetStringAsync("/_blazor/negotiate", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task RoutesAgentAndOtlpToTheirConfiguredServices()
    {
        await using WebApplication web = await StartUpstreamAsync("web", TestContext.CancellationToken);
        await using WebApplication agent = await StartUpstreamAsync("agent", TestContext.CancellationToken);
        await using WebApplication resources = await StartUpstreamAsync("resources", TestContext.CancellationToken);
        await using WebApplication otlp = await StartUpstreamAsync("otlp", TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web),
                ["ReverseProxy:Clusters:agent:Destinations:agent:Address"] = Address(agent),
                ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = Address(resources),
                ["ReverseProxy:Clusters:observability:Destinations:observability:Address"] = Address(otlp),
                ["Vigiloom:Gateway:SourceIdentityAddress"] = Address(otlp)
            })));
        using HttpClient client = factory.CreateClient();
        Assert.AreEqual("web", await client.GetStringAsync("/status", TestContext.CancellationToken));
        using HttpResponseMessage agentDenied = await client.GetAsync("/api/v1/agent/identity", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, agentDenied.StatusCode);
        using HttpResponseMessage enrollment = await client.PostAsync("/api/v1/agent/enroll", null, TestContext.CancellationToken);
        Assert.AreEqual("resources", await enrollment.Content.ReadAsStringAsync(TestContext.CancellationToken));
        using HttpResponseMessage otlpDenied = await client.GetAsync("/api/v1/otlp/v1/metrics", TestContext.CancellationToken);
        Assert.AreNotEqual(HttpStatusCode.OK, otlpDenied.StatusCode);
        using HttpResponseMessage denied = await client.GetAsync("/api/v1/agent-management/devices", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [TestMethod]
    [DataRow("/api/v1/devices")]
    [DataRow("/api/v1/groups")]
    public async Task ResourceRoutesEnforceApiCredentialPermissions(string path)
    {
        await using WebApplication web = await StartUpstreamAsync("web", TestContext.CancellationToken);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = builder.Build();
        identity.MapPost("/internal/identity/api-credentials/validate", (VerifyApiCredentialRequest request) =>
            request.Value switch
            {
                "vlg_read" => Results.Json(new VerifiedApiCredentialResponse(Guid.CreateVersion7(), "read", false)),
                "vlg_write" => Results.Json(new VerifiedApiCredentialResponse(Guid.CreateVersion7(), "write", true)),
                _ => Results.Unauthorized()
            });
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web),
                ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = Address(web),
                ["Services:Identity:Url"] = Address(identity)
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using HttpResponseMessage anonymous = await client.GetAsync(path, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using HttpResponseMessage anonymousApi = await client.GetAsync("/api/v1/events", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousApi.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_read");
        using HttpResponseMessage read = await client.GetAsync(path, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
        using HttpResponseMessage generalRead = await client.GetAsync("/api/v1/events", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, generalRead.StatusCode);
        using HttpResponseMessage denied = await client.PostAsync(path, null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_write");
        using HttpResponseMessage write = await client.PostAsync(path, null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, write.StatusCode);
        foreach (string? adminPath in new[] { "/api/v1/accounts", "/api/v1/agent-management/devices", "/api/v1/settings/ping" })
        {
            using HttpResponseMessage adminDenied = await client.GetAsync(adminPath, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, adminDenied.StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_revoked");
        using HttpResponseMessage revoked = await client.GetAsync(path, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [TestMethod]
    [DataRow("/api/v1/devices")]
    [DataRow("/api/v1/groups")]
    public async Task ResourceRoutesEnforceCookieRolesAndRevocation(string path)
    {
        await using WebApplication web = await StartUpstreamAsync("web", TestContext.CancellationToken);
        await using WebApplication operations = await StartUpstreamAsync("operations", TestContext.CancellationToken);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication identity = builder.Build();
        Guid account = Guid.CreateVersion7();
        string? role = "Read only";
        bool revoked = false;
        identity.MapPost("/internal/identity/cookies/validate", () => revoked ? Results.Unauthorized() : Results.Json(new ValidatedCookieResponse([
            new(ClaimTypes.NameIdentifier, account.ToString("D"), ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY"),
            new(ClaimTypes.Role, role, ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY")
        ])));
        await identity.StartAsync(TestContext.CancellationToken);
        static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web),
                ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = Address(web),
                ["ReverseProxy:Clusters:network:Destinations:network:Address"] = Address(web),
                ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = Address(web),
                ["ReverseProxy:Clusters:operations:Destinations:operations:Address"] = Address(operations),
                ["Services:Identity:Url"] = Address(identity)
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        CookieAuthenticationOptions options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        ClaimsIdentity claims = new([new Claim(ClaimTypes.NameIdentifier, account.ToString("D")), new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
        AuthenticationProperties properties = new() { IssuedUtc = DateTimeOffset.UtcNow.AddHours(-7), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) };
        string cookie = options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(claims), properties, IdentityConstants.ApplicationScheme));
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={cookie}");
        using HttpResponseMessage read = await client.GetAsync(path, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
        using HttpResponseMessage ownPassword = await client.PutAsync("/api/v1/session/password", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, ownPassword.StatusCode);
        Assert.IsFalse(read.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies) &&
            setCookies.Any(value => value.StartsWith(options.Cookie.Name + "=", StringComparison.Ordinal)),
            "Gateway must not renew the Web session cookie.");
        foreach (string? adminPath in new[] { "/api/v1/accounts", "/api/v1/agent-management/devices", "/api/v1/settings/ping" })
        {
            using HttpResponseMessage adminDenied = await client.GetAsync(adminPath, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Forbidden, adminDenied.StatusCode);
        }
        using HttpResponseMessage denied = await client.PostAsync(path, null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (HttpResponseMessage deniedLine = await client.GetAsync("/api/v1/admin/line", TestContext.CancellationToken))
            Assert.AreEqual(HttpStatusCode.Forbidden, deniedLine.StatusCode);
        role = "Administrator";
        Assert.AreEqual("operations", await client.GetStringAsync("/api/v1/admin/line", TestContext.CancellationToken));
        Assert.AreEqual("web", await client.GetStringAsync("/api/v1/agent-management/metric-settings/platform", TestContext.CancellationToken));
        Assert.AreEqual("web", await client.GetStringAsync("/api/v1/agent-management/replay-policy", TestContext.CancellationToken));
        Assert.AreEqual("web", await client.GetStringAsync("/api/v1/settings/agent-inbox", TestContext.CancellationToken));
        Assert.AreEqual("web", await client.GetStringAsync($"/api/v1/agent-management/devices/{Guid.CreateVersion7():D}/log-sources", TestContext.CancellationToken));
        foreach (string? adminPath in new[] { "/api/v1/accounts", "/api/v1/agent-management/devices", "/api/v1/settings/ping" })
        {
            using HttpResponseMessage adminRead = await client.GetAsync(adminPath, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, adminRead.StatusCode);
        }
        using HttpResponseMessage write = await client.PostAsync(path, null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, write.StatusCode);
        revoked = true;
        using HttpResponseMessage rejected = await client.GetAsync(path, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [TestMethod]
    public async Task PublicRoutesDoNotValidateSessionAtGateway()
    {
        await using WebApplication web = await StartUpstreamAsync("web", TestContext.CancellationToken);
        await using WebApplication operations = await StartUpstreamAsync("operations", TestContext.CancellationToken);
        string address = web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = address,
                ["ReverseProxy:Clusters:operations:Destinations:operations:Address"] = operations.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single(),
                ["Services:Identity:Url"] = "http://127.0.0.1:1"
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        CookieAuthenticationOptions options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        ClaimsIdentity claims = new([new Claim(ClaimTypes.NameIdentifier, Guid.CreateVersion7().ToString("D")), new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
        string cookie = options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(claims), IdentityConstants.ApplicationScheme));
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={cookie}");
        Assert.AreEqual("web", await client.GetStringAsync("/status", TestContext.CancellationToken));
        Assert.AreEqual("web", await client.GetStringAsync("/api/v1/public/status", TestContext.CancellationToken));
        using HttpResponseMessage webhook = await client.PostAsync("/api/v1/line/webhook", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, webhook.StatusCode);
        Assert.AreEqual("operations", await webhook.Content.ReadAsStringAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task AgentRequestsRequireValidatedCredentialExceptEnrollmentAndRecovery()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication agent = builder.Build();
        bool sawSecureForward = false;
        agent.MapGet("/api/v1/agent/identity", (HttpContext context) =>
        {
            sawSecureForward = context.Request.Headers["X-Forwarded-Proto"] == "https";
            if (context.Request.Headers.Authorization == "Bearer limited-agent")
            {
                context.Response.Headers.RetryAfter = "25";
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }
            return context.Request.Headers.Authorization == "Bearer valid-agent"
                ? Results.Json(new { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7() })
                : Results.Unauthorized();
        });
        agent.MapPost("/api/v1/agent/heartbeat", () => Results.NoContent());
        agent.MapPost("/api/v1/agent/enroll", () => Results.Ok());
        agent.MapPost("/api/v1/agent/recover", () => Results.Ok());
        agent.MapPost("/api/v1/agent/rotation/start", () => Results.NoContent());
        agent.MapPost("/api/v1/agent/rotation/finish", (HttpContext context) =>
            context.Request.Headers.Authorization == "Bearer pending-agent" ? Results.NoContent() : Results.Unauthorized());
        await agent.StartAsync(TestContext.CancellationToken);
        string address = agent.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:agent:Destinations:agent:Address"] = address,
                ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = address,
                ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = address,
                ["Vigiloom:Gateway:AgentIdentityAddress"] = address
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using HttpResponseMessage missing = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, missing.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-agent");
        using HttpResponseMessage invalid = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "limited-agent");
        using HttpResponseMessage limited = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.AreEqual("25", limited.Headers.RetryAfter?.ToString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-agent");
        using HttpResponseMessage valid = await client.PostAsync("/api/v1/agent/heartbeat", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, valid.StatusCode);
        Assert.IsTrue(sawSecureForward);
        client.DefaultRequestHeaders.Authorization = null;
        using HttpResponseMessage enrollment = await client.PostAsync("/api/v1/agent/enroll", null, TestContext.CancellationToken);
        using HttpResponseMessage recovery = await client.PostAsync("/api/v1/agent/recover", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, enrollment.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, recovery.StatusCode);
        using HttpResponseMessage rotationStart = await client.PostAsync("/api/v1/agent/rotation/start", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, rotationStart.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "pending-agent");
        using HttpResponseMessage rotationFinish = await client.PostAsync("/api/v1/agent/rotation/finish", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, rotationFinish.StatusCode);
    }

    [TestMethod]
    public async Task OtlpForwardsPayloadWithoutCredentialsAndDiscoveryStillRequiresAKey()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication observability = builder.Build();
        Guid sourceId = Guid.CreateVersion7();
        byte[]? received = [];
        string? identityAddress = null;
        string? upstreamAddress = null;
        observability.MapGet("/internal/telemetry/report-key/identity", (HttpContext context) =>
        {
            identityAddress = context.Request.Headers["X-Forwarded-For"].ToString();
            return context.Request.Headers.Authorization == "Bearer valid-source"
                ? Results.Json(new { KeyId = sourceId }) : Results.Unauthorized();
        });
        observability.MapGet("/internal/v1/reception/networks", () => new Vigiloom.Contracts.Services.OtlpNetworks(true, [], ""));
        observability.MapPost("/api/v1/otlp/v1/metrics", async (HttpContext context) =>
        {
            Assert.IsFalse(context.Request.Headers.ContainsKey("Authorization"));
            upstreamAddress = context.Request.Headers["X-Forwarded-For"].ToString();
            using MemoryStream buffer = new();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            received = buffer.ToArray();
            return Results.Bytes([9, 8], "application/x-protobuf");
        });
        observability.MapPost("/api/v1/service-discovery/observations", () => Results.NoContent());
        await observability.StartAsync(TestContext.CancellationToken);
        string address = observability.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:observability:Destinations:observability:Address"] = address,
                ["Vigiloom:Gateway:SourceIdentityAddress"] = address
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using HttpResponseMessage missing = await client.PostAsync("/api/v1/otlp/v1/metrics", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, missing.StatusCode);
        Assert.IsNull(identityAddress);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-source");
        using HttpResponseMessage invalid = await client.PostAsync("/api/v1/service-discovery/observations", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-source");
        using ByteArrayContent content = new([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        using HttpResponseMessage result = await client.PostAsync("/api/v1/otlp/v1/metrics", content, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3 }, received);
        Assert.AreSequenceEqual(new byte[] { 9, 8 }, await result.Content.ReadAsByteArrayAsync(TestContext.CancellationToken));
        HttpContext forwarded = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.42");
            context.Request.Scheme = "https";
            context.Request.Method = "POST";
            context.Request.Path = "/api/v1/otlp/v1/metrics";
            context.Request.Headers.Authorization = "Bearer valid-source";
            context.Request.Body = new MemoryStream([1, 2, 3]);
        }, TestContext.CancellationToken);
        Assert.AreEqual(StatusCodes.Status200OK, forwarded.Response.StatusCode);
        Assert.AreEqual("192.0.2.42", upstreamAddress);
        using HttpResponseMessage discovery = await client.PostAsync("/api/v1/service-discovery/observations", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, discovery.StatusCode);
        using HttpResponseMessage internalEndpoint = await client.GetAsync("/internal/telemetry/report-key/identity", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, internalEndpoint.StatusCode);
        using HttpClient insecure = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        insecure.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-source");
        using HttpResponseMessage insecureResult = await insecure.PostAsync("/api/v1/otlp/v1/metrics", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, insecureResult.StatusCode);
    }

    [TestMethod]
    public async Task OtlpChecksOnlyTrustedForwardersAndRefreshesWithoutFailingOpen()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        int reads = 0;
        int accepted = 0;
        bool allowAll = false;
        bool available = true;
        upstream.MapGet("/internal/v1/reception/networks", () =>
        {
            Interlocked.Increment(ref reads);
            return available ? Results.Ok(new Vigiloom.Contracts.Services.OtlpNetworks(allowAll,
                ["192.0.2.0/24", "2001:db8::/48"], "v")) : Results.StatusCode(503);
        });
        upstream.MapPost("/api/v1/otlp/v1/{signal}", () => { Interlocked.Increment(ref accepted); return Results.NoContent(); });
        await upstream.StartAsync(TestContext.CancellationToken);
        string address = upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        PolicyClock clock = new();
        using WebApplicationFactory<Program> gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Vigiloom:Gateway:TrustedProxies:0", "10.0.0.1");
            host.UseSetting("Vigiloom:Gateway:SourceIdentityAddress", address);
            host.UseSetting("ReverseProxy:Clusters:observability:Destinations:observability:Address", address);
            host.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        async Task<int> Send(string ip, string signal, string? forwarded = null)
        {
            HttpContext result = await gateway.Server.SendAsync(request =>
            {
                request.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                request.Request.Method = "POST";
                request.Request.Path = $"/api/v1/otlp/v1/{signal}";
                if (forwarded is not null) request.Request.Headers["X-Forwarded-For"] = forwarded;
            }, TestContext.CancellationToken);
            return result.Response.StatusCode;
        }
        int[] results = await Task.WhenAll(Send("192.0.2.12", "logs"), Send("::ffff:192.0.2.13", "metrics"),
            Send("2001:db8::27", "traces"), Send("198.51.100.2", "logs", "192.0.2.13"),
            Send("10.0.0.1", "metrics", "192.0.2.15"), Send("10.0.0.1", "traces", "192.0.2.15, 198.51.100.3"));
        Assert.AreSequenceEqual(new[] { 204, 204, 204, 403, 204, 403 }, results);
        Assert.AreEqual(4, accepted);
        Assert.AreEqual(1, reads);
        clock.Advance();
        allowAll = true;
        Assert.AreEqual(204, await Send("198.51.100.2", "metrics"));
        clock.Advance();
        available = false;
        Assert.AreEqual(503, await Send("198.51.100.2", "metrics"));
        Assert.AreEqual(5, accepted);
        clock.Advance();
        available = true;
        allowAll = false;
        Assert.AreEqual(403, await Send("198.51.100.2", "metrics"));
        Assert.AreEqual(4, reads);
    }

    private sealed class PolicyClock : TimeProvider
    {
        private long timestamp;
        public override long GetTimestamp() => timestamp;
        public void Advance() => timestamp += 6 * TimestampFrequency;
    }

    [TestMethod]
    public async Task OtlpReceiverOutageReturnsProtobufUnavailable()
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vigiloom:Gateway:SourceIdentityAddress"] = "http://127.0.0.1:1",
                ["ReverseProxy:Clusters:observability:Destinations:observability:Address"] = "http://127.0.0.1:1"
            })));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid-source");
        using HttpResponseMessage response = await client.PostAsync("/api/v1/otlp/v1/metrics", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        Assert.IsFalse(string.IsNullOrEmpty(Google.Rpc.Status.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(TestContext.CancellationToken)).Message));
    }

    [TestMethod]
    public async Task PublicStatusStreamForwardsEventsWithoutBuffering()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication web = builder.Build();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        web.MapGet("/api/v1/public/devices/{id}/events", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: first\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await release.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("data: second\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        });
        await web.StartAsync(TestContext.CancellationToken);
        string address = web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:web:Destinations:web:Address"] = address
            })));
        using HttpClient client = factory.CreateClient();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{Guid.CreateVersion7():D}/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using StreamReader reader = new(stream);
            Assert.AreEqual("data: first", await reader.ReadLineAsync(timeout.Token));
            Assert.AreEqual("", await reader.ReadLineAsync(timeout.Token));
            release.TrySetResult();
            Assert.AreEqual("data: second", await reader.ReadLineAsync(timeout.Token));
        }
        finally { release.TrySetResult(); }
    }

    private static async Task<WebApplication> StartUpstreamAsync(string name, CancellationToken token)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        WebApplication app = builder.Build();
        app.MapGet("/internal/telemetry/report-key/identity", () => Results.Unauthorized());
        app.MapGet("/openapi/v1.json", () => name + "-doc");
        app.MapMethods("/{**path}", ["GET", "POST", "PUT", "PATCH", "DELETE"], () => name);
        await app.StartAsync(token);
        return app;
    }

}
