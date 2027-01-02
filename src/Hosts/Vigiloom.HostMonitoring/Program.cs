using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring;
using Vigiloom.HostMonitoring.Esxi;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.Diagnostics;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Hangfire;
using Hangfire.SqlServer;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.Services.AddScoped<HostAuditRetention>();
builder.Services.AddOpenApi(options =>
{
    options.ShouldInclude = description => description.RelativePath?.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase) == true;
    options.AddDocumentTransformer<PublicApiOpenApi>();
    options.AddOperationTransformer<PublicApiOpenApiOperation>();
});
builder.AddVigiloomSelfTelemetry("Vigiloom.Host");
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness<HostMonitoringDbContext>>("database", timeout: DependencyReadiness.Timeout);
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddSingleton<AgentForwarding>();
builder.Services.AddOptions<IdentityOptions>();
builder.Services.AddAntiforgery();
builder.Services.AddVigiloomIdentityCookieClient();
builder.Services.AddVigiloomIdentityCredentialClient();
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddAuthentication().AddVigiloomApiCredentials();
builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
{
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
    options.Events.OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<IdentityCookieValidator>().ValidateAsync(context);
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(options => options.AddVigiloomAccessPolicies());
builder.Services.AddVigiloomApiRateLimiting(builder.Configuration);
builder.Services.AddModuleSqlServer<HostMonitoringDbContext>(services =>
    services.GetRequiredService<IConfiguration>().GetConnectionString("HostMonitoring")
        ?? throw new InvalidOperationException("ConnectionStrings:HostMonitoring is required."),
    "agent", pooled: true, migrationHistory: HostMonitoringDbContext.MigrationHistory);
builder.Services.AddServiceDiscovery();
HostSession.RegisterClient(builder.Services, builder.Configuration);
builder.Services.AddHttpClient<IHostLogSink, OperationsLogSink>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient("host-log-retention", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://vigiloom-observability";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IHostLogIdentities, OperationsLogIdentities>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IHostWorkRetentionDays, OperationsWorkRetentionDays>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<HostObservationReceiver>();
builder.Services.AddScoped<HostHeartbeat>();
builder.Services.AddScoped<HostAgentConfiguration>();
builder.Services.AddScoped<HostQueueCapacity>();
builder.Services.AddScoped<HostMetricConfiguration>();
builder.Services.AddScoped<HostMonitoringThresholds>();
builder.Services.AddScoped<HostAuditFeed>();
builder.Services.AddScoped<HostReceiverMonitoring>();
builder.Services.AddScoped<HostInboxSettings>();
builder.Services.AddScoped<HostReplayPolicy>();
builder.Services.AddScoped<HostMonitoringLogConfiguration>();
builder.Services.AddScoped<HostAgentMonitoring>();
builder.Services.AddScoped<HostMetricReader>();
builder.Services.AddScoped<Vigiloom.HostMonitoring.Application.HostMetrics.HostLoadReader>();
builder.Services.AddScoped<OutboxWriter>();
builder.Services.AddScoped<IOperationAuditWriter<OperationAudit>, EventAuditWriter>();
builder.Services.AddScoped<HostUpdateResults>();
builder.Services.AddScoped<DiagnosticStore>();
builder.Services.AddScoped<WatchdogManagement>();
builder.Services.AddSingleton<DiagnosticVolume>();
builder.Services.AddScoped<HostInboxCleanup>();
builder.Services.AddScoped<HostLogIdentityCleanup>();
builder.Services.AddScoped<HostWorkRetention>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AgentHeartbeatLimits>();
if (builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    builder.Services.AddSchedulingReadiness(builder.Configuration);
    builder.Services.AddHangfire((services, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
        .UseSqlServerStorage(services.GetRequiredService<IConfiguration>().GetConnectionString("Scheduling")
            ?? throw new InvalidOperationException("ConnectionStrings:Scheduling is required."), SchedulingRegistration.StorageOptions(prepareSchema: false)));
    builder.Services.AddScoped<HostInboxRetentionJob>(); builder.Services.AddScoped<IHostInboxRetentionJob>(services => services.GetRequiredService<HostInboxRetentionJob>());
    builder.Services.AddScoped<HostMetricMaintenance>(); builder.Services.AddScoped<IHostMetricMaintenance>(services => services.GetRequiredService<HostMetricMaintenance>());
    builder.Services.AddHostedService<HostInboxRetentionSchedule>();
    builder.Services.AddHostedService<HostMetricMaintenanceSchedule>();
    builder.Services.AddHangfireServer(options => { options.Queues = ["host"]; options.IsLightweightServer = true; });
}
builder.Services.AddHttpClient("resources", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient("operations", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient("security", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Security:Url"] ?? "http://vigiloom-security";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IRecordedAgentTargetReader, RecordedAgentTargets>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<EsxiStore>();
builder.Services.AddSingleton<NetworkCounters>();
builder.Services.AddSingleton<Collector>();
builder.Services.AddHostedService<PollWorker>();
if (builder.Configuration.GetConnectionString("Garnet") is { Length: > 0 } cacheAddress)
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
    {
        StackExchange.Redis.ConfigurationOptions options = StackExchange.Redis.ConfigurationOptions.Parse(cacheAddress);
        options.AbortOnConnectFail = false;
        return StackExchange.Redis.ConnectionMultiplexer.Connect(options);
    });
builder.Services.AddSingleton<LogChannelCache>();
ISignalRServerBuilder signalR = builder.Services.AddSignalR()
    .AddHubOptions<AgentChannel>(options => options.MaximumReceiveMessageSize = AgentHeartbeatEndpoint.HubMessageBytes);
if (builder.Configuration.GetConnectionString("SignalR") is { Length: > 0 } backplane)
    signalR.AddStackExchangeRedis(backplane);
bool rabbitEnabled = builder.Configuration.GetValue("RabbitMQ:Enabled", true);
if (rabbitEnabled)
{
    Vigiloom.Infrastructure.Messaging.EventTopology eventTopology = Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.Create(builder.Configuration);
    Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEvents(builder.Services, eventTopology);
    Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEventWorkReceiver<AgentChangeHandler>(builder.Services,
        Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.For(eventTopology, builder.Configuration, "agent"));
    builder.Services.AddScoped<IHostSecurityWorkWriter, HostSecurityWorkWriter>();
    builder.Services.AddScoped(provider => new OutboxDispatcher(provider.GetRequiredService<IConfiguration>().GetConnectionString("HostMonitoring")
        ?? throw new InvalidOperationException("ConnectionStrings:HostMonitoring is required."), provider.GetServices<IOutboxHandler>(),
        provider.GetRequiredService<ILogger<OutboxDispatcher>>()));
    builder.Services.AddHostedService<WorkDispatcher>();
}
builder.Services.AddChangeSignals(builder.Configuration);
WebApplication? app = builder.Build();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapPost("/internal/v1/audit/retention/count", async (AuditRetentionRequest request, HostAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero ? Results.BadRequest() : Results.Ok(await retention.CountAsync(request, token)));
app.MapPost("/internal/v1/audit/retention/delete", async (AuditRetentionRequest request, HostAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero || request.BatchSize is < 1 or > 500 ? Results.BadRequest() : Results.Ok(await retention.DeleteAsync(request, token)));
if (app.Environment.IsDevelopment()) app.MapOpenApi();
ForwardedHeadersOptions? forwardedHeaders = TrustedProxyForwarding.Create(builder.Configuration);
if (forwardedHeaders is not null) app.UseForwardedHeaders(forwardedHeaders);
app.SeparateAgentChannelDuration();
app.UseAuthentication();
app.UseAuthorization();
app.UseApiChangeSignals();
app.UseRateLimiter();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/v1/agent/channel") ||
    context.Request.Path.Equals("/api/v1/agent/identity", StringComparison.OrdinalIgnoreCase) ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/yara-scans") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/inventory-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/inventory/status") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/integrity-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/integrity-status") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/baseline-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/batches") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/heartbeat") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/queue-session") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/queue-capacity") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update-results") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/diagnostics") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/version-assignment") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update/targets") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/update/packages") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/metric-settings") ||
    context.Request.Path.StartsWithSegments("/api/v1/agent/log-settings"), agent => agent.UseMiddleware<AgentAccess>());
app.MapHub<AgentChannel>("/api/v1/agent/channel", options =>
    options.ApplicationMaxBufferSize = AgentHeartbeatEndpoint.HubMessageBytes);
app.MapGet("/api/v1/agent/identity", (HttpContext context) =>
{
    RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new AgentIdentityResponse(identity.AgentId, identity.DeviceId));
}).Produces<AgentIdentityResponse>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(429).ProducesProblem(503)
  .WithSummary("Inspect the current Agent identity");
app.MapAgentSecuritySettingsEndpoints();
app.MapGet("/api/v1/agent/yara-scans/next", async (HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
    using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync("internal/v1/yara-scans/next", identity, token);
    if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return Results.NoContent();
    response.EnsureSuccessStatusCode();
    Vigiloom.Contracts.Agent.Security.YaraScanJob? job = await response.Content.ReadFromJsonAsync<Vigiloom.Contracts.Agent.Security.YaraScanJob>(cancellationToken: token);
    return job is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(job);
}).Produces<Vigiloom.Contracts.Agent.Security.YaraScanJob>().Produces(204).ProducesProblem(401).ProducesProblem(503);
app.MapAgentBatchEndpoints();
app.MapAgentUpdateDownloadEndpoints();
app.MapGet("/api/v1/agent/version-assignment", async (HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
    using HttpResponseMessage response = await clients.CreateClient("resources").GetAsync($"internal/v1/agents/{identity.AgentId:D}/target", token);
    if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return Results.NoContent();
    response.EnsureSuccessStatusCode();
    AgentVersionTarget? target = await response.Content.ReadFromJsonAsync<AgentVersionTarget>(cancellationToken: token);
    return target is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(target);
}).Produces<AgentVersionTarget>().Produces(204).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
    .WithSummary("Read the authenticated Agent's current version assignment");
app.MapEsxi();
app.MapHostAgentSettingsEndpoints();
app.MapHostQueueCapacityEndpoints();
app.MapHostMetricSettingsEndpoints();
app.MapHostThresholdEndpoints();
app.MapHostAuditEndpoints();
app.MapHostLogSettingsEndpoints();
app.MapHostInboxEndpoints();
app.MapGet("/internal/v1/agent-receiver/status", async (HostReceiverMonitoring receiver, CancellationToken token) =>
    Results.Ok(new AgentReceiverSnapshot(await receiver.LastCommittedBatchAsync(token))));
app.MapHostAgentStatusEndpoints();
app.MapDiagnostics();
app.MapHostMetricEndpoints();
app.MapPost("/api/v1/agent/heartbeat", AgentHeartbeatEndpoint.ReceiveAsync)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(AgentHeartbeatEndpoint.MaximumBytes))
    .Accepts<AgentHeartbeatReport>(true, "application/json")
    .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(413).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
    .WithSummary("Record an authenticated Agent heartbeat");
app.MapPost("/api/v1/agent/update-results", AgentUpdateResultEndpoint.ReceiveAsync)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(AgentUpdateResultEndpoint.MaximumBytes))
    .Accepts<AgentUpdateResult>("application/json")
    .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(413).ProducesProblem(415).ProducesProblem(429)
    .WithSummary("Record an authenticated Agent update result");
app.MapPost("/internal/v1/agents/fleet", (FleetLookup lookup, HostUpdateResults results, CancellationToken token) =>
    results.ReadFleetAsync(lookup, token));
app.MapGet("/internal/v1/agents/{id:guid}/update-status", async (Guid id, HostUpdateResults results, CancellationToken token) =>
    await results.GetAsync(id, token) is { } status ? Results.Ok(status) : Results.NotFound());
app.MapPost("/internal/v1/agent-package-usage", async (AgentPackageUsageRequest request, IDbContextFactory<HostMonitoringDbContext> contexts,
    IHttpClientFactory clients, CancellationToken token) =>
{
    await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
    Guid[] ids = await db.AgentStatuses.AsNoTracking().Where(x => x.RuntimeVersion == request.Version && x.RuntimeIdentifier == request.RuntimeIdentifier)
        .Select(x => x.Id).ToArrayAsync(token);
    if (ids.Length == 0) return Results.Ok(new AgentPackageUsageResponse(false));
    using HttpResponseMessage response = await clients.CreateClient("resources").PostAsJsonAsync("internal/v1/agents/active", ids, token);
    response.EnsureSuccessStatusCode();
    Guid[] active = await response.Content.ReadFromJsonAsync<Guid[]>(cancellationToken: token)
        ?? throw new InvalidOperationException("Resources returned an empty Agent list.");
    return Results.Ok(new AgentPackageUsageResponse(active.Length != 0));
});
app.MapGet("/api/v1/agent/queue-session", async (HttpContext context, HostHeartbeat service, CancellationToken token) =>
{
    context.Response.Headers.CacheControl = "no-store";
    AgentQueueSession? session = await service.GetSessionAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, token);
    return session is null ? Results.Unauthorized() : Results.Ok(session);
}).Produces<AgentQueueSession>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(429).ProducesProblem(503)
  .WithSummary("Inspect the current Agent queue-report session");
app.MapPost("/api/v1/agent/queue-session", async (AgentQueueSessionRequest request, HttpContext context, HostHeartbeat service, CancellationToken token) =>
    await service.BeginSessionAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, request, token) switch
    {
        AgentIdentityStatus.Success => Results.NoContent(),
        AgentIdentityStatus.Conflict => Results.Conflict(),
        _ => Results.Unauthorized()
    }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024))
    .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(413).ProducesProblem(429).ProducesProblem(503)
    .WithSummary("Atomically establish an idempotent Agent queue-report session");
app.MapGet("/api/v1/agent/settings", async (HttpContext context, HostAgentConfiguration service, CancellationToken token) =>
{
    AgentSettingsSnapshot? snapshot = await service.GetForAgentAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, token);
    if (snapshot is null) return Results.Unauthorized();
    if (context.Request.Query["features"] != "1") snapshot = snapshot with { Settings = snapshot.Settings with { Features = null } };
    EntityTagHeaderValue tag = new($"\"{snapshot.EntityTag}\"");
    context.Response.GetTypedHeaders().ETag = tag;
    context.Response.Headers.CacheControl = "private, no-store";
    IList<EntityTagHeaderValue> requested = context.Request.GetTypedHeaders().IfNoneMatch;
    if (requested?.Any(x => x.Equals(EntityTagHeaderValue.Any) || x.Compare(tag, useStrongComparison: false)) == true)
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Ok(snapshot);
}).Produces<AgentSettingsSnapshot>().Produces(StatusCodes.Status304NotModified).ProducesProblem(401).ProducesProblem(503)
    .WithSummary("Read effective settings for the authenticated Agent");
app.MapHostInventoryDeliveries();
app.MapGet("/internal/v1/security-batches/{agentId:guid}/{batchId:guid}", async (Guid agentId, Guid batchId, Guid? deviceId,
    IDbContextFactory<HostMonitoringDbContext> contexts, CancellationToken token) =>
{
    await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
    byte[]? payload = await db.HostSecurityBatches.AsNoTracking().Where(x => x.AgentId == agentId && x.BatchId == batchId &&
            (deviceId == null || x.DeviceId == deviceId))
        .Select(x => x.Payload).SingleOrDefaultAsync(token);
    if (payload is not null) return Results.File(payload, "application/json");
    if (deviceId is Guid device && await db.Set<DeletedHostDevice>().AnyAsync(x => x.DeviceId == device, token))
        return Results.StatusCode(StatusCodes.Status410Gone);
    return Results.NotFound();
});
app.MapDelete("/internal/v1/security-batches/{agentId:guid}/{batchId:guid}", async (Guid agentId, Guid batchId, Guid? deviceId,
    IDbContextFactory<HostMonitoringDbContext> contexts, CancellationToken token) =>
{
    await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
    await db.HostSecurityBatches.Where(x => x.AgentId == agentId && x.BatchId == batchId &&
        (deviceId == null || x.DeviceId == deviceId)).ExecuteDeleteAsync(token);
    return Results.NoContent();
});
app.MapPost("/internal/v1/agents/{id:guid}/notifications/{kind}", async (Guid id, string kind, IHubContext<AgentChannel> hub, CancellationToken token) =>
{
    string? method = kind switch { "update" => "UpdateAvailable", "scan" => "ScanAvailable", _ => null };
    if (method is null) return Results.BadRequest();
    await hub.Clients.Group(AgentChannel.Group(id)).SendAsync(method, token);
    return Results.Accepted();
});
app.Run();

public partial class Program;
