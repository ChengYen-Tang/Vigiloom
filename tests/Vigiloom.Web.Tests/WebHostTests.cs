extern alias ResourcesHost;

using System.Net;
using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ResourcesHost::Vigiloom.Resources.Persistence;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class WebHostTests(TestContext testContext)
{
    [TestMethod]
    public async Task RetainedCircuit_StopsBothSessionChecksWhenHostShutsDown()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory("Development");
        await using AsyncServiceScope circuit = factory.Services.CreateAsyncScope();
        IWorkspaceIdentityClient account = circuit.ServiceProvider.GetRequiredService<IWorkspaceIdentityClient>();
        IdentityRevalidatingAuthenticationStateProvider provider =
            (IdentityRevalidatingAuthenticationStateProvider)circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        ClaimsPrincipal user = new(new ClaimsIdentity([new Claim(SessionLifetime.ExpirationClaim,
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture))], "test"));
        TaskCompletionSource<AuthenticationState> snapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SetAuthenticationState(snapshot.Task);
        Assert.IsFalse(account.Stopping.IsCancellationRequested);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(account.Stopping, testContext.CancellationToken);
        Task<WorkspaceIdentity?> refresh = account.GetAsync(lifetime.Token);
        Assert.IsFalse(refresh.IsCompleted);

        // Keep the circuit alive past shutdown, as happens when a disconnected tab can reconnect.
        await factory.DisposeAsync();
        Assert.IsTrue(account.Stopping.IsCancellationRequested);
        snapshot.SetResult(new AuthenticationState(user));
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh);
        await Assert.ThrowsAsync<OperationCanceledException>(() => account.GetAsync(testContext.CancellationToken));
        Assert.IsFalse(await provider.RevalidateAsync(user, testContext.CancellationToken));
    }

    [TestMethod]
    public async Task PublicStaticAssets_DoNotRevalidateAnAuthenticatedCookie()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development").WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<CountingValidator>();
                services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
                    options.Events.OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<CountingValidator>().ValidateAsync(context));
            });
        });
        using HttpClient client = CreateClient(factory);
        CookieAuthenticationOptions? options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, "test-user"), new Claim(ClaimTypes.Name, "test-user")], IdentityConstants.ApplicationScheme);
        AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        }, IdentityConstants.ApplicationScheme);
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat!.Protect(ticket)}");
        CountingValidator counter = factory.Services.GetRequiredService<CountingValidator>();
        using (HttpResponseMessage asset = await client.GetAsync("/_framework/blazor.web.js", testContext.CancellationToken)) Assert.AreEqual(HttpStatusCode.OK, asset.StatusCode);
        Assert.AreEqual(0, counter.Count);
        using (HttpResponseMessage page = await client.GetAsync("/", testContext.CancellationToken)) Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsGreaterThan(0, counter.Count);
    }

    [TestMethod]
    [DataRow("/_content/MudBlazor/MudBlazor.min.css")]
    [DataRow("/_content/MudBlazor/MudBlazor.min.js")]
    [DataRow("/_content/Vizor.ECharts/js/vizor-echarts-bundle-min.js")]
    public async Task SharedComponentAssets_AreAvailable(string path)
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development");
        using HttpClient client = CreateClient(factory);
        using HttpResponseMessage response = await client.GetAsync(path, testContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task ApiRateLimit_ReturnsProblemDetailsAndRetryAfter()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development").WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vigiloom:Authentication:ApiRequestsPerMinute"] = "2"
            }));
        });
        using HttpClient client = CreateClient(factory);
        for (int request = 0; request < 2; request++)
        {
            using HttpResponseMessage response = await client.GetAsync("/api/v1/access", testContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using HttpResponseMessage rejected = await client.GetAsync("/api/v1/access", testContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.AreEqual("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(TimeSpan.FromSeconds(60), rejected.Headers.RetryAfter?.Delta);
        using JsonDocument body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(testContext.CancellationToken));
        Assert.AreEqual("too_many_requests", body.RootElement.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task LoginRateLimit_ReturnsTooManyRequests()
    {
        using WebApplicationFactory<Program> original = CreateFactory("Development");
        using WebApplicationFactory<Program> factory = original.WithWebHostBuilder(
            builder => builder.UseSetting("Vigiloom:Authentication:RequestsPerMinute", "2"));
        using HttpClient client = CreateClient(factory);
        for (int request = 0; request < 2; request++)
        {
            using HttpResponseMessage allowed = await client.GetAsync("/account/login", testContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        }
        using HttpResponseMessage rejected = await client.GetAsync("/account/login", testContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Home_ShowsAnonymousMonitoringProjectionDuringPrerender(bool hasPeriods)
    {
        PublishedDirectory published = new(hasPeriods);
        using WebApplicationFactory<Program> original = CreateFactory("Development");
        using WebApplicationFactory<Program> factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPublicStatusClient>();
            services.AddSingleton<IPublicStatusClient>(published);
        }));
        using HttpClient client = CreateClient(factory);

        using HttpResponseMessage response = await client.GetAsync("/", testContext.CancellationToken);
        string html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(testContext.CancellationToken));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        Assert.Contains("監控總覽", html);
        Assert.Contains("/account/login?ReturnUrl=%2F", html);
        Assert.DoesNotContain("平台管理", html);
        Assert.Contains("navigation-select group-filter", html);
        Assert.Contains("overview-trend", html);
        Assert.Contains("overview-resources", html);
        Assert.Contains("最新變化", html);
        Assert.Contains("網路測速", html);
        Assert.DoesNotContain("overview-all-events", html);
        if (hasPeriods)
        {
            Assert.Contains("服務正常", html);
            Assert.Contains("1 / 1", html);
            Assert.Contains("<!--Blazor:", html);
            Assert.Contains("\"type\":\"auto\"", html);
        }
        else
        {
            Assert.Contains("目前沒有可見的監控對象", html);
            Assert.DoesNotContain("0 / 0", html);
        }
        Assert.AreEqual(0, published.IndividualReads);
    }

    [TestMethod]
    [DataRow("Development")]
    [DataRow("Production")]
    public async Task Liveness_WithoutConfiguredDatabase_ReturnsHealthy(string environment)
    {
        using WebApplicationFactory<Program> factory = CreateFactory(environment);
        using HttpClient client = CreateClient(factory);

        using HttpResponseMessage response = await client.GetAsync("/health/live", testContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("Healthy", await response.Content.ReadAsStringAsync(testContext.CancellationToken));
    }

    [TestMethod]
    public async Task DatabaseHealth_WithoutConfiguredDatabase_IsUnhealthy()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development");
        using HttpClient client = CreateClient(factory);
        HealthCheckService checks = factory.Services.GetRequiredService<HealthCheckService>();

        HealthReport report = await checks.CheckHealthAsync(check => check.Tags.Contains("platform"), testContext.CancellationToken);

        Assert.AreEqual(HealthStatus.Unhealthy, report.Status);
        Assert.AreEqual(HealthStatus.Unhealthy, report.Entries["scheduling-database"].Status);
        using HttpResponseMessage live = await client.GetAsync("/health/live", testContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, live.StatusCode);
    }

    [TestMethod]
    public async Task OpenApi_InDevelopment_ReturnsDocument()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development");
        using HttpClient client = CreateClient(factory);

        using HttpResponseMessage response = await client.GetAsync("/openapi/v1.json", testContext.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(testContext.CancellationToken));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNotNull(document.RootElement.GetProperty("openapi").GetString());
        Assert.AreEqual(JsonValueKind.Object, document.RootElement.GetProperty("paths").ValueKind);
        JsonElement schemes = document.RootElement.GetProperty("components").GetProperty("securitySchemes");
        Assert.AreEqual("bearer", schemes.GetProperty("ApiBearer").GetProperty("scheme").GetString());
        Assert.AreEqual("cookie", schemes.GetProperty("BrowserSession").GetProperty("in").GetString());
        JsonElement paths = document.RootElement.GetProperty("paths");
        Assert.IsTrue(paths.GetProperty("/api/v1/operations/audit/line").GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        JsonElement publicSecurity = paths.GetProperty("/api/v1/public/devices").GetProperty("get").GetProperty("security");
        Assert.AreEqual(0, publicSecurity.GetArrayLength());
        JsonElement publicationPath = paths.GetProperty("/api/v1/admin/publications/{kind}/{id}");
        JsonElement publicationRead = publicationPath.GetProperty("get").GetProperty("security")[0];
        Assert.IsTrue(publicationRead.TryGetProperty("BrowserSession", out _));
        Assert.IsFalse(publicationRead.TryGetProperty("ApiBearer", out _));
        JsonElement publicationWrite = publicationPath.GetProperty("put").GetProperty("security")[0];
        Assert.IsTrue(publicationWrite.TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(publicationWrite.TryGetProperty("Antiforgery", out _));
        Assert.IsTrue(paths.GetProperty("/api/v1/operations/audit/publications").GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        JsonElement accessSecurity = paths.GetProperty("/api/v1/access").GetProperty("get").GetProperty("security")[0];
        Assert.IsTrue(accessSecurity.TryGetProperty("ApiBearer", out _));
        JsonElement audit = paths.GetProperty("/api/v1/operations/audit").GetProperty("get");
        JsonElement auditSecurity = audit.GetProperty("security");
        Assert.AreEqual(1, auditSecurity.GetArrayLength());
        Assert.IsTrue(auditSecurity[0].TryGetProperty("BrowserSession", out _));
        Assert.IsFalse(auditSecurity[0].TryGetProperty("ApiBearer", out _));
        Assert.IsFalse(auditSecurity[0].TryGetProperty("AgentBearer", out _));
        Assert.Contains("Administrator", audit.GetProperty("description").GetString()!);
        JsonElement replayAudit = paths.GetProperty("/api/v1/operations/audit/agent-replay").GetProperty("get");
        Assert.IsTrue(replayAudit.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", replayAudit.GetProperty("description").GetString()!);
        JsonElement inboxAudit = paths.GetProperty("/api/v1/operations/audit/agent-inbox").GetProperty("get");
        Assert.IsTrue(inboxAudit.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", inboxAudit.GetProperty("description").GetString()!);
        Assert.IsTrue(paths.GetProperty("/api/v1/operations/audit/host-metric-retention").GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        JsonElement telemetryRetention = paths.GetProperty("/api/v1/settings/telemetry/retention");
        Assert.IsTrue(telemetryRetention.GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(telemetryRetention.GetProperty("put").GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsTrue(paths.GetProperty("/api/v1/operations/audit/telemetry-retention").GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        JsonElement serviceAudit = paths.GetProperty("/api/v1/operations/audit/service-approvals").GetProperty("get");
        Assert.IsTrue(serviceAudit.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", serviceAudit.GetProperty("description").GetString()!);
        JsonElement intelligencePolicy = paths.GetProperty("/api/v1/admin/intelligence/sources/{sourceId}/policy").GetProperty("put");
        Assert.IsTrue(intelligencePolicy.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(intelligencePolicy.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsFalse(intelligencePolicy.GetProperty("security")[0].TryGetProperty("ApiBearer", out _));
        JsonElement advisoryProgress = paths.GetProperty("/api/v1/admin/intelligence/sources/{sourceId}/advisory-progress").GetProperty("get");
        Assert.IsTrue(advisoryProgress.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        JsonElement advisoryRecovery = paths.GetProperty("/api/v1/admin/intelligence/sources/{sourceId}/advisory-recovery").GetProperty("post");
        Assert.IsTrue(advisoryRecovery.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(advisoryRecovery.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsFalse(advisoryRecovery.GetProperty("security")[0].TryGetProperty("ApiBearer", out _));
        JsonElement advisoryCredential = paths.GetProperty("/api/v1/admin/intelligence/sources/{sourceId}/advisory-credential").GetProperty("put");
        Assert.IsTrue(advisoryCredential.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(advisoryCredential.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsFalse(advisoryCredential.GetProperty("security")[0].TryGetProperty("ApiBearer", out _));
        JsonElement intelligenceAudit = paths.GetProperty("/api/v1/operations/audit/intelligence").GetProperty("get");
        Assert.IsTrue(intelligenceAudit.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", intelligenceAudit.GetProperty("description").GetString()!);
        Assert.IsFalse(paths.TryGetProperty("/api/v1/service-discovery/candidates", out _));
        JsonElement template = paths.GetProperty("/api/v1/service-reception/collector-template").GetProperty("get");
        Assert.IsTrue(template.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", template.GetProperty("description").GetString()!);
        Assert.IsTrue(template.GetProperty("responses").GetProperty("200").GetProperty("content").TryGetProperty("application/yaml", out _));
        Assert.IsTrue(template.GetProperty("responses").TryGetProperty("401", out _));
        Assert.IsTrue(template.GetProperty("responses").TryGetProperty("403", out _));
        Assert.IsTrue(template.GetProperty("responses").TryGetProperty("429", out _));
        JsonElement applicationTemplate = paths.GetProperty("/api/v1/service-reception/application-template").GetProperty("get");
        Assert.IsTrue(applicationTemplate.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", applicationTemplate.GetProperty("description").GetString()!);
        Assert.IsTrue(applicationTemplate.GetProperty("responses").GetProperty("200").GetProperty("content").TryGetProperty("text/plain", out _));
        Assert.IsTrue(applicationTemplate.GetProperty("responses").TryGetProperty("401", out _));
        Assert.IsTrue(applicationTemplate.GetProperty("responses").TryGetProperty("403", out _));
        Assert.IsTrue(applicationTemplate.GetProperty("responses").TryGetProperty("429", out _));
        JsonElement collectorObservation = paths.GetProperty("/api/v1/service-reception/collector-observations/{serviceId}").GetProperty("get");
        Assert.IsTrue(collectorObservation.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", collectorObservation.GetProperty("description").GetString()!);
        JsonElement registerApplication = paths.GetProperty("/api/v1/service-discovery/services").GetProperty("post");
        Assert.IsTrue(registerApplication.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(registerApplication.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.Contains("Administrator", registerApplication.GetProperty("description").GetString()!);
        Assert.IsTrue(registerApplication.GetProperty("responses").TryGetProperty("429", out _));
        Assert.IsTrue(registerApplication.GetProperty("responses").GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        JsonElement instancePolicy = paths.GetProperty("/api/v1/service-instances/policy");
        JsonElement instancePolicyWrite = instancePolicy.GetProperty("put");
        Assert.IsTrue(instancePolicyWrite.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(instancePolicyWrite.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsTrue(instancePolicyWrite.GetProperty("responses").TryGetProperty("429", out _));
        Assert.Contains("Administrator", instancePolicyWrite.GetProperty("description").GetString()!);
        JsonElement instanceAudit = paths.GetProperty("/api/v1/operations/audit/service-instances").GetProperty("get");
        Assert.IsTrue(instanceAudit.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", instanceAudit.GetProperty("description").GetString()!);
        JsonElement serviceAction = paths.GetProperty("/api/v1/service-discovery/services/{serviceId}/{action}").GetProperty("post");
        Assert.IsTrue(serviceAction.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(serviceAction.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        Assert.IsTrue(serviceAction.GetProperty("responses").TryGetProperty("429", out _));
        JsonElement feed = paths.GetProperty("/api/v1/operations/audit-feed/{source}").GetProperty("get");
        JsonElement feedSecurity = feed.GetProperty("security");
        Assert.AreEqual(1, feedSecurity.GetArrayLength());
        Assert.IsTrue(feedSecurity[0].TryGetProperty("BrowserSession", out _));
        Assert.Contains("Administrator", feed.GetProperty("description").GetString()!);
        JsonElement platform = paths.GetProperty("/api/v1/operations/platform-status").GetProperty("get");
        JsonElement platformSecurity = platform.GetProperty("security");
        Assert.AreEqual(1, platformSecurity.GetArrayLength());
        Assert.IsTrue(platformSecurity[0].TryGetProperty("BrowserSession", out _));
        Assert.IsFalse(platformSecurity[0].TryGetProperty("ApiBearer", out _));
        Assert.IsFalse(platformSecurity[0].TryGetProperty("AgentBearer", out _));
        Assert.Contains("Administrator", platform.GetProperty("description").GetString()!);
        JsonElement createSecurity = paths.GetProperty("/api/v1/accounts").GetProperty("post").GetProperty("security")[0];
        Assert.IsTrue(createSecurity.TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(createSecurity.TryGetProperty("Antiforgery", out _));
        JsonElement createResponses = paths.GetProperty("/api/v1/accounts").GetProperty("post").GetProperty("responses");
        Assert.Contains("AccountCreatedResponse", createResponses.GetProperty("201").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString() ?? "");
        foreach (string? code in new[] { "400", "401", "403", "409", "429" })
            Assert.IsTrue(createResponses.GetProperty(code).GetProperty("content").TryGetProperty("application/problem+json", out _));
        JsonElement renameResponses = paths.GetProperty("/api/v1/accounts/{id}/name").GetProperty("put").GetProperty("responses");
        Assert.IsTrue(renameResponses.TryGetProperty("204", out _));
        JsonElement accessResponses = paths.GetProperty("/api/v1/access").GetProperty("get").GetProperty("responses");
        Assert.IsTrue(accessResponses.TryGetProperty("401", out _));
        Assert.IsTrue(accessResponses.TryGetProperty("429", out _));
    }

    [TestMethod]
    public async Task OpenApi_InProduction_IsNotExposed()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = CreateClient(factory);

        using HttpResponseMessage response = await client.GetAsync("/openapi/v1.json", testContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    [DataRow("Development")]
    [DataRow("Production")]
    public async Task MissingApi_ReturnsProblemDetails_InsteadOfHtml(string environment)
    {
        using WebApplicationFactory<Program> factory = CreateFactory(environment);
        using HttpClient client = CreateClient(factory);

        using HttpResponseMessage response = await client.GetAsync("/api/v1/not-implemented", testContext.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(testContext.CancellationToken));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(404, document.RootElement.GetProperty("status").GetInt32());
    }

    private static WebApplicationFactory<Program> CreateFactory(string environment) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Vigiloom"] = "Server=127.0.0.1,1;Database=VigiloomWebTestUnavailable;User Id=test;Password=not-a-real-secret;TrustServerCertificate=True;Connect Timeout=1",
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1"
            }));
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

    private sealed class CountingValidator : ISecurityStampValidator
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public Task ValidateAsync(CookieValidatePrincipalContext context)
        {
            Interlocked.Increment(ref count);
            return Task.CompletedTask;
        }
    }

    private sealed class PublishedDirectory(bool hasPeriods) : IPublicStatusClient
    {
        private readonly Guid serviceId = Guid.CreateVersion7();
        private int calls;
        public int IndividualReads => Volatile.Read(ref calls);
        private Task<T> Unexpected<T>()
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<T>(new InvalidOperationException("Unexpected prerender public-status query."));
        }
        public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken token) =>
            Task.FromResult(new PublicPage<PublicGroup>([], page, false));
        public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken token) => Unexpected<PublicGroup?>();
        public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken token) =>
            Task.FromResult(new PublicPage<PublicDevice>([], page, false));
        public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken token) => Unexpected<PublicDevice?>();
        public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken token) =>
            Task.FromResult(new PublicPage<PublicService>(hasPeriods ? [new(serviceId, "Public API", "Healthy") { HasPublicPeriods = true }] : [], page, false));
        public Task<PublicService?> ServiceAsync(Guid id, CancellationToken token) => Unexpected<PublicService?>();
        public Task<PublicDeviceHistory?> DeviceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) => Unexpected<PublicDeviceHistory?>();
        public Task<PublicServiceHistory?> ServiceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) => Unexpected<PublicServiceHistory?>();
        public Task<PublicServiceHealthPeriods?> ServicePeriodsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
            hasPeriods && id == serviceId
                ? Task.FromResult<PublicServiceHealthPeriods?>(new([new(from, to, "Healthy", false)], to))
                : Unexpected<PublicServiceHealthPeriods?>();
    }
}
