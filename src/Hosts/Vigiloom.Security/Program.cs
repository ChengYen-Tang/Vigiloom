using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Security.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Security;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Application.Intelligence.Sigma;
using Vigiloom.Security.Application.Intelligence.Baselines;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Security.Application.Baseline;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Intelligence.Advisories;
using Vigiloom.Security.Application.Intelligence.SignatureBase;
using Vigiloom.Security.Jobs;
using Hangfire;
using Hangfire.SqlServer;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Security.Application.ScheduledJobs;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.Services.AddAntiforgery();
builder.Services.AddOpenApi(options =>
{
    options.ShouldInclude = description => description.RelativePath?.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase) == true;
    options.AddDocumentTransformer<PublicApiOpenApi>();
    options.AddOperationTransformer<PublicApiOpenApiOperation>();
});
builder.AddVigiloomSelfTelemetry("Vigiloom.Security");
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness<SecurityAnalysisDbContext>>("database", timeout: DependencyReadiness.Timeout);
builder.Services.AddModuleSqlServer<SecurityAnalysisDbContext>(services =>
    services.GetRequiredService<IConfiguration>().GetConnectionString("Security")
        ?? throw new InvalidOperationException("ConnectionStrings:Security is required."), "security", pooled: true);
builder.Services.AddServiceDiscovery();
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddOptions<IdentityOptions>();
builder.Services.AddVigiloomIdentityCookieClient();
builder.Services.AddVigiloomIdentityCredentialClient();
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddAuthentication().AddVigiloomApiCredentials();
builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
{
    options.Events.OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<IdentityCookieValidator>().ValidateAsync(context);
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(options => options.AddVigiloomAccessPolicies());
builder.Services.AddVigiloomApiRateLimiting(builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<YaraScans>();
builder.Services.AddScoped<YaraLibrary>();
builder.Services.AddScoped<AgentSecuritySettings>();
builder.Services.AddScoped<IBaselineSource, BaselineSource>();
builder.Services.AddScoped<InventoryConfiguration>();
builder.Services.AddScoped<InventoryQuery>();
builder.Services.AddScoped<RuntimeQuery>();
builder.Services.AddScoped<InventoryAuditFeed>();
builder.Services.AddScoped<InventoryChangeQuery>();
builder.Services.AddScoped<IntegrityConfiguration>();
builder.Services.AddScoped<IntegrityQuery>();
builder.Services.AddScoped<IntegrityChangeQuery>();
builder.Services.AddScoped<SigmaDetectionHistory>();
builder.Services.AddScoped<SigmaEvidenceReader>();
builder.Services.AddScoped<IocDetectionHistory>();
builder.Services.AddScoped<VulnerabilityMonitoring>();
builder.Services.AddScoped<IKevCatalog, KevCatalog>();
builder.Services.AddScoped<BaselineRemoteSources>();
builder.Services.AddScoped<IAgentBaselineSyncReader>(services => services.GetRequiredService<BaselineRemoteSources>());
builder.Services.AddScoped<IBaselineExceptionReader>(services => services.GetRequiredService<BaselineRemoteSources>());
builder.Services.AddScoped<BaselineQuery>();
builder.Services.AddScoped<IntelligenceStatus>();
builder.Services.AddScoped<CustomBaselineStage>();
bool temporalEnabled = builder.Configuration.GetValue("Temporal:Enabled", true);
bool rabbitEnabled = builder.Configuration.GetValue("RabbitMQ:Enabled", temporalEnabled);
if (builder.Configuration.GetValue("Hangfire:Enabled", false))
{
    if (!rabbitEnabled)
        throw new InvalidOperationException("RabbitMQ must be enabled for security intelligence audit delivery.");
    builder.Services.AddSchedulingReadiness(builder.Configuration);
    builder.Services.AddHangfire((services, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
        .UseSqlServerStorage(services.GetRequiredService<IConfiguration>().GetConnectionString("Scheduling")
            ?? throw new InvalidOperationException("ConnectionStrings:Scheduling is required."), SchedulingRegistration.StorageOptions(prepareSchema: false)));
    builder.Services.AddHangfireServer(options => { options.Queues = ["security"]; options.IsLightweightServer = true; });
    builder.Services.AddHostedService<RetiredSecuritySchedule>();
    builder.Services.AddScoped<IntelligenceRefresh>();
    builder.Services.AddScoped<DebianRefresh>();
    builder.Services.AddScoped<UbuntuRefresh>();
    builder.Services.AddScoped<MsrcRefresh>();
    builder.Services.AddScoped<EpssRefresh>();
    builder.Services.AddScoped<SigmaRefresh>();
    builder.Services.AddScoped<SignatureRefresh>();
    builder.Services.AddScoped<BaselineRefresh>();
    builder.Services.AddScoped<AdvisoryRefresh>();
    builder.Services.AddScoped<InventoryExpiry>();
    builder.Services.AddScoped<IntegrityExpiry>();
    builder.Services.AddScoped<LinuxReassessment>();
    builder.Services.AddScoped<WindowsReassessment>();
    builder.Services.AddSingleton<MicrosoftCatalogCache>();
    builder.Services.AddScoped<IntelligenceRefreshJob>(); builder.Services.AddScoped<IIntelligenceRefreshJob>(services => services.GetRequiredService<IntelligenceRefreshJob>()); builder.Services.AddHostedService<IntelligenceRefreshSchedule>();
    builder.Services.AddScoped<DebianRefreshJob>(); builder.Services.AddScoped<IDebianRefreshJob>(services => services.GetRequiredService<DebianRefreshJob>()); builder.Services.AddHostedService<DebianRefreshSchedule>();
    builder.Services.AddScoped<UbuntuRefreshJob>(); builder.Services.AddScoped<IUbuntuRefreshJob>(services => services.GetRequiredService<UbuntuRefreshJob>()); builder.Services.AddHostedService<UbuntuRefreshSchedule>();
    builder.Services.AddScoped<MsrcRefreshJob>(); builder.Services.AddScoped<IMsrcRefreshJob>(services => services.GetRequiredService<MsrcRefreshJob>()); builder.Services.AddHostedService<MsrcRefreshSchedule>();
    builder.Services.AddScoped<EpssRefreshJob>(); builder.Services.AddScoped<IEpssRefreshJob>(services => services.GetRequiredService<EpssRefreshJob>()); builder.Services.AddHostedService<EpssRefreshSchedule>();
    builder.Services.AddScoped<SigmaRefreshJob>(); builder.Services.AddScoped<ISigmaRefreshJob>(services => services.GetRequiredService<SigmaRefreshJob>()); builder.Services.AddHostedService<SigmaRefreshSchedule>();
    builder.Services.AddScoped<SignatureRefreshJob>(); builder.Services.AddScoped<ISignatureRefreshJob>(services => services.GetRequiredService<SignatureRefreshJob>()); builder.Services.AddHostedService<SignatureRefreshSchedule>();
    builder.Services.AddScoped<BaselineRefreshJob>(); builder.Services.AddScoped<IBaselineRefreshJob>(services => services.GetRequiredService<BaselineRefreshJob>()); builder.Services.AddHostedService<BaselineRefreshSchedule>();
    builder.Services.AddScoped<AdvisoryRefreshJob>(); builder.Services.AddScoped<IAdvisoryRefreshJob>(services => services.GetRequiredService<AdvisoryRefreshJob>()); builder.Services.AddHostedService<AdvisoryRefreshSchedule>();
    builder.Services.AddScoped<InventoryExpiryJob>(); builder.Services.AddScoped<IInventoryExpiryJob>(services => services.GetRequiredService<InventoryExpiryJob>()); builder.Services.AddHostedService<InventoryExpirySchedule>();
    builder.Services.AddScoped<IntegrityExpiryJob>(); builder.Services.AddScoped<IIntegrityExpiryJob>(services => services.GetRequiredService<IntegrityExpiryJob>()); builder.Services.AddHostedService<IntegrityExpirySchedule>();
    builder.Services.AddScoped<LinuxReassessmentJob>(); builder.Services.AddScoped<ILinuxReassessmentJob>(services => services.GetRequiredService<LinuxReassessmentJob>()); builder.Services.AddHostedService<LinuxReassessmentSchedule>();
    builder.Services.AddScoped<WindowsReassessmentJob>(); builder.Services.AddScoped<IWindowsReassessmentJob>(services => services.GetRequiredService<WindowsReassessmentJob>()); builder.Services.AddHostedService<WindowsReassessmentSchedule>();
    builder.Services.AddHttpClient(IntelligenceHttp.KevClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateKevHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.DebianClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateDebianHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.UbuntuClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateKevHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.MsrcClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateKevHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.EpssClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateKevHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.MicrosoftCatalogClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateMicrosoftCatalogHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.AdvisoryClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateAdvisoryHandler);
    builder.Services.AddHttpClient(IntelligenceHttp.RepositoryClientName).ConfigurePrimaryHttpMessageHandler(IntelligenceHttp.CreateAdvisoryHandler);
}
builder.Services.AddHttpClient<ResourceDevices>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IDeviceAgentSource>(services => services.GetRequiredService<ResourceDevices>());
builder.Services.AddScoped<IAgentOwnerResolver>(services => services.GetRequiredService<ResourceDevices>());
builder.Services.AddScoped<IAgentOwnerVerifier>(services => services.GetRequiredService<ResourceDevices>());
builder.Services.AddScoped<IDeviceContextSource>(services => services.GetRequiredService<ResourceDevices>());
builder.Services.AddHttpClient("host", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Host:Url"] ?? "http://vigiloom-host-monitoring";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient("observability", (services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://vigiloom-observability").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient("operations", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IHostLogReader, OperationsHostLogs>((services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
if (temporalEnabled)
{
    builder.Services.AddVigiloomTemporalClient(builder.Configuration["Temporal:Address"] ?? "localhost:7233",
        builder.Configuration["Temporal:Namespace"] ?? "default");
    builder.Services.AddScoped<TemporalOutboxHandler>();
    builder.Services.AddVigiloomTemporalWorker<SecurityWorkHandler>(builder.Configuration["Work:SecurityQueue"] ?? "vigiloom.security.agent");
    builder.Services.AddVigiloomTemporalWorker<SecurityWorkHandler>(builder.Configuration["Work:SecurityLogQueue"] ?? "vigiloom.security.logs");
}
if (rabbitEnabled)
{
    Vigiloom.Infrastructure.Messaging.EventTopology eventTopology = Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.Create(builder.Configuration);
    Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEvents(builder.Services, eventTopology);
    Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEventWorkReceiver<SecurityWorkHandler>(builder.Services,
        Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.For(eventTopology, builder.Configuration, "security"),
        consumerCount: Math.Clamp(builder.Configuration.GetValue("RabbitMQ:SecurityConsumers", 4), 1, 16));
    builder.Services.AddScoped<IOperationAuditWriter<OperationAudit>, EventAuditWriter>();
    builder.Services.AddScoped<IntelligencePublication>();
    builder.Services.AddScoped<IntelligenceRevocation>();
    builder.Services.AddScoped<IntelligencePolicy>();
    builder.Services.AddScoped<AdvisoryCredentials>();
    builder.Services.AddScoped<AdvisoryRecovery>();
    builder.Services.AddScoped<KevOfflineImport>();
    builder.Services.AddScoped<BaselineExceptions>();
    builder.Services.AddScoped(provider => new OutboxWriter(SecurityPublishers(provider)));
    builder.Services.AddScoped<ISigmaCatalog, SigmaCatalog>();
    builder.Services.AddHostDetection();
    builder.Services.AddScoped<INotificationWriter>(services =>
        new EventNotificationWriter(new OutboxWriter(SecurityPublishers(services), maxPayloadLength: null)));
    builder.Services.AddScoped<IYaraScanNotifier, YaraScanNotifier>();
    builder.Services.AddScoped<IYaraTimelineWriter, YaraTimelineWriter>();
    builder.Services.AddScoped<IDetectionTimelineWriter, DetectionTimelineWriter>();
}
if (rabbitEnabled || temporalEnabled)
{
    builder.Services.AddScoped(provider => new OutboxDispatcher(provider.GetRequiredService<IConfiguration>().GetConnectionString("Security")
        ?? throw new InvalidOperationException("ConnectionStrings:Security is required."), provider.GetServices<IOutboxHandler>(),
        provider.GetRequiredService<ILogger<OutboxDispatcher>>()));
    builder.Services.AddHostedService<WorkDispatcher>();
}
static IEnumerable<IOutboxHandler> SecurityPublishers(IServiceProvider provider)
{
    yield return new Vigiloom.Infrastructure.Messaging.EventOutboxHandler(provider.GetRequiredService<Vigiloom.Infrastructure.Messaging.RabbitEventPublisher>());
    if (provider.GetService<TemporalOutboxHandler>() is { } temporal) yield return temporal;
}

builder.Services.AddScoped(_ => new WorkHistoryRetention(builder.Configuration.GetConnectionString("Security")
    ?? throw new InvalidOperationException("ConnectionStrings:Security is required.")));
builder.Services.AddChangeSignals(builder.Configuration);
WebApplication? app = builder.Build();
app.MapHealthChecks("/health/ready").AllowAnonymous();
if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.MapPost("/internal/v1/host-log-work/completed", async (Guid[] deliveryIds, IDbContextFactory<SecurityAnalysisDbContext> contexts, CancellationToken token) =>
{
    if (deliveryIds.Length > 500 || deliveryIds.Any(id => id.Version != 7)) return Results.BadRequest();
    if (deliveryIds.Length == 0) return Results.Ok(Array.Empty<Guid>());
    await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
    string ids = System.Text.Json.JsonSerializer.Serialize(deliveryIds);
    // A worker may have reserved a receipt but not committed it. Retention checks it again later.
    Guid[] completed = await db.Database.SqlQuery<Guid>($"""
        SELECT r.[MessageId] AS [Value]
        FROM [scheduling].[WorkReceipts] AS r WITH (READPAST, READCOMMITTEDLOCK)
        INNER JOIN OPENJSON({ids}) WITH ([id] uniqueidentifier '$') AS input ON input.[id] = r.[MessageId]
        """).ToArrayAsync(token);
    return Results.Ok(completed);
});
ForwardedHeadersOptions? forwardedHeaders = TrustedProxyForwarding.Create(builder.Configuration);
if (forwardedHeaders is not null) app.UseForwardedHeaders(forwardedHeaders);
app.UseAuthentication();
app.UseAuthorization();
app.UseApiChangeSignals();
app.UseRateLimiter();
app.MapPublicInventory();
app.MapPublicIntelligenceEndpoints();
app.MapPublicSigma();
app.MapPublicInventorySettings();
app.MapPublicIntegrity();
app.MapPublicIntegrityScopes();
app.MapPublicBaseline();
app.MapPublicVulnerabilities();
app.MapPublicDetections();
app.MapPublicYara();
app.MapWorkHistoryEndpoints();
app.MapPost("/internal/v1/inventory-settings/audit", async (OperationAuditQuery query, InventoryAuditFeed audit, CancellationToken token) =>
    AuditFeedLimits.Valid(query) ? Results.Ok(await audit.QueryAsync(query, token)) : Results.BadRequest());
app.UseWhen(context => context.Request.Path.StartsWithSegments("/internal/v1/yara-scans"), branch =>
    branch.Use(async (context, next) =>
    {
        try { await next(context); }
        catch (ArgumentException) { context.Response.StatusCode = StatusCodes.Status400BadRequest; }
    }));
app.MapGet("/health/live", () => Results.Ok());
app.MapIntelligenceStatusEndpoints();
app.MapCustomBaselineEndpoints();
app.MapIntelligenceImportEndpoints();
app.MapSigmaRuleEndpoints();
app.MapGet("/internal/v1/devices/{deviceId:guid}/baseline", async (Guid deviceId, BaselineQuery query, CancellationToken token) =>
    await query.GetAsync(deviceId, token) is { } result ? Results.Ok(result) : Results.NotFound());
app.MapPost("/internal/v1/devices/{deviceId:guid}/baseline-exceptions", async (Guid deviceId, BaselineExceptionCommand command, IServiceProvider services, CancellationToken token) =>
{
    BaselineExceptions? exceptions = services.GetService<BaselineExceptions>();
    return exceptions is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) :
        Results.Ok(await exceptions.RecordAsync(deviceId, command.Input.SourceKey, command.Input.RevisionId, command.Input.Reason, command.ActorId, token));
});
app.MapSecurityRetentionEndpoints();
RouteGroupBuilder? vulnerabilities = app.MapGroup("/internal/v1/devices/{deviceId:guid}/vulnerabilities");
vulnerabilities.MapGet("/", async (Guid deviceId, int page, int gapPage, string? search, int? state, string? rankingVersion, VulnerabilityMonitoring monitoring, CancellationToken token) =>
{
    try { return await monitoring.GetCurrentAsync(deviceId, page, search, state, token, gapPage, rankingVersion) is { } result ? Results.Ok(result) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
vulnerabilities.MapGet("/{findingId:guid}/history", async (Guid deviceId, Guid findingId, DateTimeOffset from, DateTimeOffset until, string? cursor, VulnerabilityMonitoring monitoring, CancellationToken token) =>
{
    try { return await monitoring.GetHistoryAsync(deviceId, findingId, from, until, cursor, token) is { } result ? Results.Ok(result) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
RouteGroupBuilder? detections = app.MapGroup("/internal/v1/devices/{deviceId:guid}/detections");
detections.MapGet("/sigma", async (Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, SigmaDetectionHistory history, CancellationToken token) =>
{
    try { return await history.GetEventsAsync(deviceId, from, until, cursor, token) is { } page ? Results.Ok(page) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
detections.MapGet("/sigma-gaps", async (Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, SigmaDetectionHistory history, CancellationToken token) =>
{
    try { return await history.GetGapsAsync(deviceId, from, until, cursor, token) is { } page ? Results.Ok(page) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
detections.MapGet("/ioc", async (Guid deviceId, DateTimeOffset from, DateTimeOffset until, int page, IocDetectionHistory history, CancellationToken token) =>
{
    try { return await history.GetAsync(deviceId, from, until, page, token) is { } result ? Results.Ok(result) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
app.MapGet("/internal/v1/agent-settings/{deviceId:guid}/inventory", async (Guid deviceId, AgentSecuritySettings settings, CancellationToken token) =>
    deviceId.Version == 7 ? Results.Ok(await settings.InventoryAsync(deviceId, token)) : Results.BadRequest());
app.MapGet("/internal/v1/agent-settings/{deviceId:guid}/integrity", async (Guid deviceId, AgentSecuritySettings settings, CancellationToken token) =>
    deviceId.Version == 7 ? Results.Ok(await settings.IntegrityAsync(deviceId, token)) : Results.BadRequest());
app.MapGet("/internal/v1/agent-settings/{deviceId:guid}/baseline", async (Guid deviceId, AgentSecuritySettings settings, CancellationToken token) =>
    deviceId.Version == 7 ? Results.Ok(await settings.BaselineAsync(deviceId, token)) : Results.BadRequest());
app.MapPost("/internal/v1/agent-inventory-status", async (HttpResponse response, RegisteredAgentIdentity identity, AgentSecuritySettings settings, CancellationToken token) =>
{
    if (identity.AgentId.Version != 7 || identity.DeviceId.Version != 7 || identity.DeviceGeneration < 0) return Results.BadRequest();
    response.Headers["Vigiloom-Rpm-Updates"] = "1";
    try { return Results.Ok(await settings.InventoryStatusAsync(identity, token)); }
    catch (TimeoutException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
});
app.MapPost("/internal/v1/agent-integrity-status/{scopeId:guid}", async (Guid scopeId, RegisteredAgentIdentity identity, AgentSecuritySettings settings, CancellationToken token) =>
{
    if (scopeId.Version != 7 || identity.AgentId.Version != 7 || identity.DeviceId.Version != 7 || identity.DeviceGeneration < 0)
        return Results.BadRequest();
    try { return Results.Ok(await settings.IntegrityStatusAsync(identity, scopeId, token)); }
    catch (TimeoutException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
});
app.MapGet("/internal/v1/inventory-settings", async (Guid? deviceId, InventoryConfiguration settings, CancellationToken token) =>
    await settings.GetAsync(deviceId, token) is { } view ? Results.Ok(view) : Results.NotFound());
RouteGroupBuilder? inventory = app.MapGroup("/internal/v1/devices/{deviceId:guid}/inventory");
inventory.MapGet("/", (Guid deviceId, Guid? agentId, InventoryQuery query, CancellationToken token) => query.GetAsync(deviceId, agentId, token));
inventory.MapGet("/network", async (Guid deviceId, Guid agentId, long deviceGeneration, InventoryQuery query, CancellationToken token) =>
    await query.GetNetworkAsync(deviceId, agentId, deviceGeneration, token) is { } snapshot ? Results.Ok(snapshot) : Results.NoContent());
inventory.MapGet("/pending-updates", async (Guid deviceId, Guid agentId, InventoryQuery query, CancellationToken token) =>
{
    try { return Results.Ok(new { Count = await query.GetPendingUpdatesAsync(deviceId, agentId, token) }); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
inventory.MapGet("/runtime", async (Guid deviceId, Guid agentId, InventorySource source, string? search,
    string? state, string? protocol, int? port, int page, RuntimeQuery query, CancellationToken token) =>
{
    try { return Results.Ok(await query.ReadAsync(deviceId, agentId, source, search, state, protocol, port, page, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
inventory.MapGet("/software", async (Guid deviceId, Guid agentId, InventorySource? source, string? search, int? page, InventoryQuery query, CancellationToken token) =>
{
    try { return Results.Ok(await query.GetSoftwareAsync(deviceId, agentId, source, search, page ?? 1, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
inventory.MapGet("/changes", async (Guid deviceId, DateTimeOffset from, DateTimeOffset until, InventorySource? source, string? cursor, InventoryChangeQuery query, CancellationToken token) =>
{
    try { return Results.Ok(await query.GetAsync(deviceId, from, until, source, cursor, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
inventory.MapGet("/{source:int}/snapshots/{snapshotId:guid}/chunks/{chunkIndex:int}", async (Guid deviceId, Guid agentId, int source, Guid snapshotId, int chunkIndex, InventoryQuery query, CancellationToken token) =>
{
    try { return await query.GetChunkAsync(deviceId, agentId, (InventorySource)source, snapshotId, chunkIndex, token) is { } chunk ? Results.Ok(chunk) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
app.MapPut("/internal/v1/inventory-settings", async (Guid? deviceId, InventorySettingsCommand command, InventoryConfiguration settings, CancellationToken token) =>
{
    if (command.ActorId == Guid.Empty || !InventoryConfiguration.Valid(command.Update?.Overrides)) return Results.BadRequest();
    if (deviceId is not null && await settings.GetAsync(deviceId, token) is null) return Results.NotFound();
    return await settings.UpdateAsync(deviceId, command.Update!, command.ActorId, token) is { } saved
        ? Results.Ok(saved) : Results.Conflict();
});
RouteGroupBuilder? integrity = app.MapGroup("/internal/v1/devices/{deviceId:guid}/integrity-scopes");
RouteGroupBuilder? integrityHistory = app.MapGroup("/internal/v1/devices/{deviceId:guid}/integrity");
integrityHistory.MapGet("/", (Guid deviceId, Guid? agentId, IntegrityQuery query, CancellationToken token) => query.GetAsync(deviceId, agentId, token));
integrityHistory.MapGet("/changes", async (Guid deviceId, DateTimeOffset from, DateTimeOffset until, Guid? scopeId, string? cursor, IntegrityChangeQuery query, CancellationToken token) =>
{
    try { return Results.Ok(await query.GetAsync(deviceId, from, until, scopeId, cursor, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
integrityHistory.MapGet("/scopes/{scopeId:guid}/snapshots/{snapshotId:guid}/chunks/{chunkIndex:int}", async (Guid deviceId, Guid agentId, Guid scopeId, Guid snapshotId, int chunkIndex, IntegrityQuery query, CancellationToken token) =>
{
    try { return await query.GetChunkAsync(deviceId, agentId, scopeId, snapshotId, chunkIndex, token) is { } chunk ? Results.Ok(chunk) : Results.NotFound(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
integrity.MapGet("/", async (Guid deviceId, IntegrityConfiguration settings, CancellationToken token) =>
    await settings.ListAsync(deviceId, token) is { } scopes ? Results.Ok(scopes) : Results.NotFound());
integrity.MapPost("/", async (Guid deviceId, IntegrityCreateCommand command, IntegrityConfiguration settings, CancellationToken token) =>
{
    try { return Results.Ok(await settings.CreateAsync(deviceId, command.Policy, command.ActorId, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
integrity.MapPut("/{scopeId:guid}", async (Guid deviceId, Guid scopeId, IntegrityUpdateCommand command, IntegrityConfiguration settings, CancellationToken token) =>
{
    try { return Results.Ok(await settings.UpdateAsync(deviceId, scopeId, command.Policy, command.Version, command.ActorId, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
integrity.MapPost("/{scopeId:guid}/retire", async (Guid deviceId, Guid scopeId, IntegrityRetireCommand command, IntegrityConfiguration settings, CancellationToken token) =>
{
    try { return Results.Ok(await settings.RetireAsync(deviceId, scopeId, command.Version, command.ActorId, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
RouteGroupBuilder? yara = app.MapGroup("/internal/v1/yara-scans");
yara.MapPost("/create", async (YaraCreateCommand command, YaraScans scans, CancellationToken token) =>
    await scans.CreateAsync(command.Identity, command.Request, command.ActorId, token) is YaraScanJob job ? Results.Ok(job) : Results.NotFound());
yara.MapPost("/next", async (RegisteredAgentIdentity identity, YaraScans scans, CancellationToken token) =>
    await scans.NextAsync(identity, token) is { } job ? Results.Ok(job) : Results.NoContent());
yara.MapGet("/devices/{deviceId:guid}", async (Guid deviceId, YaraScans scans, CancellationToken token) =>
    Results.Ok(await scans.ListAsync(deviceId, token)));
yara.MapGet("/devices/{deviceId:guid}/{scanId:guid}", async (Guid deviceId, Guid scanId, YaraScans scans, CancellationToken token) =>
    await scans.GetAsync(deviceId, scanId, token) is { } job ? Results.Ok(job) : Results.NotFound());
yara.MapPost("/devices/{deviceId:guid}/{scanId:guid}/cancel", async (Guid deviceId, Guid scanId, YaraScans scans, CancellationToken token) =>
    await scans.CancelAsync(deviceId, scanId, token) ? Results.NoContent() : Results.NotFound());
app.Run();

public partial class Program;

internal sealed record InventorySettingsCommand(InventorySettingsUpdate Update, Guid ActorId);
internal sealed record IntegrityCreateCommand(IntegrityScopeInput Policy, Guid ActorId);
internal sealed record IntegrityUpdateCommand(IntegrityScopeInput Policy, string? Version, Guid ActorId);
internal sealed record IntegrityRetireCommand(string? Version, Guid ActorId);
internal sealed record BaselineExceptionCommand(BaselineExceptionInput Input, Guid ActorId);
