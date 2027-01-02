using Vigiloom.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Gateway.Authentication;
using Vigiloom.Gateway.Telemetry;
using Vigiloom.Gateway;
using Vigiloom.Contracts.Agent;
using Yarp.ReverseProxy.Transforms;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
if (builder.Configuration.GetValue<bool>("Vigiloom:Gateway:AutoCertificate"))
{
    IConfigurationSection[]? endpoints = builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().ToArray();
    bool addHttpsEndpoint = endpoints.Length > 0 && !endpoints.Any(endpoint =>
        endpoint["Url"]?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true);
    string? urls = builder.Configuration["urls"];
    if (endpoints.Length == 0 && string.IsNullOrWhiteSpace(urls))
        builder.WebHost.UseUrls("http://localhost:5044", "https://localhost:7044");
    else if (endpoints.Length == 0 && !urls!.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(url => url.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        builder.WebHost.UseUrls(urls + ";https://+:7043");
    string? path = builder.Configuration["Vigiloom:Gateway:CertificatePath"]
        ?? builder.Configuration["Kestrel:Certificates:Default:Path"]
        ?? Path.Combine(builder.Environment.ContentRootPath, "data", "gateway.pfx");
    path = Path.GetFullPath(path, builder.Environment.ContentRootPath);
    string? password = builder.Configuration["Vigiloom:Gateway:CertificatePassword"]
        ?? builder.Configuration["Kestrel:Certificates:Default:Password"];
    Vigiloom.Gateway.Certificates.AutomaticCertificate certificate = new(path, password);
    certificate.Get();
    builder.Services.AddSingleton(certificate);
    Dictionary<string, Vigiloom.Gateway.Certificates.AutomaticCertificate> endpointCertificates = new();
    foreach (IConfigurationSection? endpoint in endpoints)
    {
        string? endpointPath = endpoint["Certificate:Path"];
        if (endpointPath is null || !endpointPath.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)) continue;
        endpointPath = Path.GetFullPath(endpointPath, builder.Environment.ContentRootPath);
        Vigiloom.Gateway.Certificates.AutomaticCertificate endpointCertificate = new(endpointPath, endpoint["Certificate:Password"]);
        endpointCertificate.Get();
        endpointCertificates.Add(endpoint.Key, endpointCertificate);
        builder.Services.AddSingleton(endpointCertificate);
    }
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ConfigureHttpsDefaults(https => https.ServerCertificateSelector = (_, _) => certificate.Get());
        Microsoft.AspNetCore.Server.Kestrel.KestrelConfigurationLoader loader = options.Configure(builder.Configuration.GetSection("Kestrel"));
        foreach (IConfigurationSection? endpoint in endpoints)
        {
            if (endpointCertificates.TryGetValue(endpoint.Key, out Vigiloom.Gateway.Certificates.AutomaticCertificate? endpointCertificate))
                loader.Endpoint(endpoint.Key, config => config.HttpsOptions.ServerCertificateSelector = (_, _) => endpointCertificate.Get());
            else if (endpoint.GetSection("Certificate").Exists() || endpoint.GetSection("Sni").Exists())
                loader.Endpoint(endpoint.Key, config => config.HttpsOptions.ServerCertificateSelector = null);
        }
        if (addHttpsEndpoint) options.ListenAnyIP(7043, listener => listener.UseHttps());
    });
}
builder.AddVigiloomSelfTelemetry("Vigiloom.Gateway");
builder.Services.AddHttpClient("WebReadiness", (services, client) =>
{
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["ReverseProxy:Clusters:web:Destinations:web:Address"] ?? "http://vigiloom-web/");
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHealthChecks().AddCheck<WebReadiness>("web",
    Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, timeout: DependencyReadiness.Timeout);
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddVigiloomIdentityCredentialClient();
builder.Services.AddVigiloomIdentityCookieClient();
builder.Services.AddOptions<IdentityOptions>();
builder.Services.AddAuthentication(options =>
{
    options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
    options.DefaultForbidScheme = IdentityConstants.ApplicationScheme;
}).AddIdentityCookies();
builder.Services.AddAuthentication().AddVigiloomApiCredentials()
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AgentAuthentication>(AgentAuthentication.SchemeName, _ => { })
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ReportAuthentication>(ReportAuthentication.SchemeName, _ => { });
builder.Services.AddHttpClient(AgentAuthentication.SchemeName, (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).AddServiceDiscovery();
builder.Services.AddHttpClient(ReportAuthentication.SchemeName, (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Vigiloom:Gateway:SourceIdentityAddress"] ?? "http://vigiloom-observability";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).AddServiceDiscovery();
builder.Services.AddSingleton<OtlpNetworkFilter>();
builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
{
    options.LoginPath = "/account/login";
    options.AccessDeniedPath = "/account/access-denied";
    options.SlidingExpiration = false;
    options.Events.OnValidatePrincipal = async context =>
    {
        await context.HttpContext.RequestServices.GetRequiredService<IdentityCookieValidator>().ValidateAsync(context);
        context.ShouldRenew = false;
    };
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(options =>
{
    options.AddVigiloomAccessPolicies();
    options.AddPolicy("GatewayReportKey", policy => policy.AddAuthenticationSchemes(ReportAuthentication.SchemeName).RequireAuthenticatedUser());
    options.AddPolicy("GatewayAgent", policy => policy.AddAuthenticationSchemes(AgentAuthentication.SchemeName).RequireAuthenticatedUser());
    options.AddPolicy("GatewayAdministrator", policy => policy.AddAuthenticationSchemes(IdentityConstants.ApplicationScheme)
        .RequireAuthenticatedUser().RequireRole(WorkspaceAccess.Administrator));
    options.AddPolicy("DenyUnmappedDeviceMethod", policy => policy.RequireAssertion(_ => false));
});
builder.Services.AddServiceDiscovery();
builder.Services.AddSingleton<AgentTransportLimits>();
builder.Services.AddSingleton<AgentForwarding>();
builder.Services.ConfigureHttpClientDefaults(client => client.AddServiceDiscovery());
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(builderContext =>
    {
        if (builderContext.Route is not { ClusterId: "host-monitoring", AuthorizationPolicy: "GatewayAgent" }) return;
        AgentForwarding forwarding = builderContext.Services.GetRequiredService<AgentForwarding>();
        builderContext.AddRequestTransform(context =>
        {
            if (context.HttpContext.Items[typeof(RegisteredAgentIdentity)] is RegisteredAgentIdentity identity)
                context.ProxyRequest.Headers.Add(AgentForwarding.Header, forwarding.Protect(context.HttpContext.Request, identity));
            return ValueTask.CompletedTask;
        });
    })
    .AddServiceDiscoveryDestinationResolver();

WebApplication? app = builder.Build();
if (app.Environment.IsDevelopment())
    app.MapGet("/openapi", () => Results.Json(new[]
    {
        new { Service = "web", Document = "/openapi/v1.json" },
        new { Service = "resources", Document = "/openapi/resources.json" },
        new { Service = "network", Document = "/openapi/network.json" },
        new { Service = "host", Document = "/openapi/host.json" },
        new { Service = "operations", Document = "/openapi/operations.json" },
        new { Service = "observability", Document = "/openapi/observability.json" },
        new { Service = "security", Document = "/openapi/security.json" }
    }));
app.UseWebSockets();
app.SeparateAgentChannelDuration();
app.Use(async (context, next) =>
{
    context.Request.Headers.Remove(AgentForwarding.Header);
    if (context.Request.Path.StartsWithSegments("/internal"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next(context);
});
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/v1/otlp"), otlp =>
{
    ForwardedHeadersOptions? ingress = TrustedProxyForwarding.Create(builder.Configuration);
    if (ingress is not null)
    {
        ingress.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
        otlp.UseForwardedHeaders(ingress);
    }
    otlp.Use(async (context, next) =>
    {
        try
        {
            if (HttpMethods.IsPost(context.Request.Method))
                await context.RequestServices.GetRequiredService<OtlpNetworkFilter>().InvokeAsync(context, next);
            else await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            await OtlpErrors.WriteAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }
        if (!context.Response.HasStarted && context.Response.StatusCode >= 400 && context.Response.ContentLength is null)
            await OtlpErrors.WriteAsync(context, context.Response.StatusCode is StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout
                ? StatusCodes.Status503ServiceUnavailable : context.Response.StatusCode);
    });
});
app.UseAuthentication();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/v1/agent/heartbeat") ||
    context.Request.Path.Equals("/api/v1/agent/identity", StringComparison.OrdinalIgnoreCase) ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/batches") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/queue-session") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update-results") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/diagnostics") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/version-assignment") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update/targets") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update/packages") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/queue-capacity") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/metric-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/log-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/inventory-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/inventory/status") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/integrity-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/integrity-status") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/baseline-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/yara-scans"),
    agent => agent.Use(async (context, next) => await context.RequestServices.GetRequiredService<AgentTransportLimits>().InvokeAsync(context, next)));
app.UseAuthorization();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapReverseProxy();
app.Run();

public partial class Program;
