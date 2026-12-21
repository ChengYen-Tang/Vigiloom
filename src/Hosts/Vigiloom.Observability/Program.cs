using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Hangfire.SqlServer;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Operations;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.BuildingBlocks.Retention;
using Vigiloom.Contracts.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using System.Threading.RateLimiting;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability;
using Vigiloom.Observability.Authentication;
using Vigiloom.Observability.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;
using StackExchange.Redis;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi(options =>
{
    options.ShouldInclude = description => description.RelativePath?.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase) == true;
    options.AddDocumentTransformer<PublicApiOpenApi>();
    options.AddOperationTransformer<PublicApiOpenApiOperation>();
});
builder.AddVigiloomSelfTelemetry("Vigiloom.Observability");
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness<ServiceObservabilityDbContext>>("database", timeout: DependencyReadiness.Timeout);
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddOptions<IdentityOptions>();
builder.Services.AddVigiloomIdentityCookieClient();
builder.Services.AddVigiloomIdentityCredentialClient();
builder.Services.AddModuleSqlServer<ServiceObservabilityDbContext>(services => services.GetRequiredService<IConfiguration>().GetConnectionString("Observability")
    ?? throw new InvalidOperationException("ConnectionStrings:Observability is required."), "service", pooled: true);
builder.Services.AddModuleSqlServer<LogAdmissionDbContext>(services => services.GetRequiredService<IConfiguration>().GetConnectionString("Observability")
    ?? throw new InvalidOperationException("ConnectionStrings:Observability is required."), "logquota");
builder.Services.AddScoped<TraceQuotaAdministration>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<SourceCredentials>();
builder.Services.AddScoped<SourceAdministration>();
builder.Services.AddScoped<ServiceInstanceAdministration>();
builder.Services.AddScoped<InstancePolicyAdministration>();
builder.Services.AddScoped<CollectorAdministration>();
builder.Services.AddScoped<CollectorObservations>();
builder.Services.AddScoped<CollectorCounters>();
builder.Services.AddScoped<SelfSourceProvider>();
builder.Services.AddSingleton(provider => new ReceptionRejectionDiagnostics(
    () => provider.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>(),
    provider.GetRequiredService<ILogger<ReceptionRejectionDiagnostics>>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<ReceptionRejectionDiagnostics>());
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddAuthentication().AddVigiloomApiCredentials().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ServiceSourceCredentialHandler>(
    ServiceSourceCredentialHandler.SchemeName, _ => { });
builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
{
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Events.OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<IdentityCookieValidator>().ValidateAsync(context);
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(options =>
{
    options.AddVigiloomAccessPolicies();
    options.AddPolicy("ServiceSource", policy => policy.AddAuthenticationSchemes(ServiceSourceCredentialHandler.SchemeName).RequireAuthenticatedUser());
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("api-client", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Clamp(builder.Configuration.GetValue("Vigiloom:Authentication:ApiRequestsPerMinute", 300), 1, 10000),
            Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
});
builder.Services.AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Observability.Application.Telemetry.Retention.RemoteHostLogRetention>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IHostLogRetention>(services => services.GetRequiredService<Vigiloom.Observability.Application.Telemetry.Retention.RemoteHostLogRetention>());
if (!string.IsNullOrWhiteSpace(builder.Configuration["Services:Security:Url"]))
{
    builder.Services.AddHttpClient<RemoteSecurityRetention>((services, client) =>
        client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Security:Url"]!.TrimEnd('/') + "/"))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
    builder.Services.AddScoped<ISecurityDetectionRetention>(services => services.GetRequiredService<RemoteSecurityRetention>());
}
Vigiloom.Infrastructure.Messaging.EventTopology? eventTopology = Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.Create(builder.Configuration);
Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEvents(builder.Services, eventTopology);
Vigiloom.Infrastructure.Messaging.EventRegistration.AddVigiloomEventWorkReceiver<ApplicationEventHandler>(builder.Services,
    Vigiloom.Infrastructure.Messaging.VigiloomEventTopology.For(eventTopology, builder.Configuration, "observability"));
builder.Services.AddVigiloomTemporalClient(builder.Configuration["Temporal:Address"] ?? "localhost:7233",
    builder.Configuration["Temporal:Namespace"] ?? "default");
builder.Services.AddScoped(_ => new WorkHistoryRetention(builder.Configuration.GetConnectionString("Observability")
    ?? throw new InvalidOperationException("ConnectionStrings:Observability is required.")));
builder.Services.AddVigiloomTemporalWorker<ApplicationEventHandler>(builder.Configuration["Work:ObservabilityQueue"] ?? "vigiloom.observability.catalog");
builder.Services.AddScoped<ApplicationStateProjection>();
builder.Services.AddHttpClient("resources", (services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped(provider => new OutboxWriter(provider.GetServices<IOutboxHandler>(), maxPayloadLength: null));
builder.Services.AddHttpClient<EventHealthTransitionSink>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<ICandidateObserver, RemoteCandidateObserver>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<SelfCandidateObserver>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://vigiloom-resources").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IApplicationLogDelivery, ApplicationLogDelivery>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IApplicationLogOverview, ApplicationLogOverview>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IApplicationLogHistory, ApplicationLogHistory>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddSingleton<MetricRollupPayloadGate>();
builder.Services.AddScoped<TelemetryHistory>();
builder.Services.AddScoped<ServiceEvidenceReader>();
builder.Services.AddScoped<ServiceHttpMetricsReader>();
builder.Services.AddScoped<StabilityReader>();
builder.Services.AddScoped<ApplicationListReader>();
builder.Services.AddScoped<HttpMetricRangeReader>();
builder.Services.AddScoped<HealthObservationReader>();
builder.Services.AddScoped<HealthTargetAdministration>();
builder.Services.AddScoped<HealthNetworkPolicyAdministration>();
builder.Services.AddHttpClient<IApplicationLogRetentionCounter, ApplicationLogRetentionCounter>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IOperationAuditWriter<OperationAudit>, EventAuditWriter>();
builder.Services.AddScoped<TelemetryRetentionSettings>();
builder.Services.AddHttpClient<IReceptionLogTimes, ReceptionLogTimes>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped(services => new ReceptionOverview(
    services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>(),
    services.GetService<IReceptionLogTimes>(), services.GetRequiredService<ILogger<ReceptionOverview>>())
{
    Diagnostics = services.GetService<DiagnosticBuffer>()
});
builder.Services.AddScoped<ReceptionRejectionReader>();
StabilityOptions stability = new();
builder.Configuration.GetSection("Vigiloom:Stability").Bind(stability);
stability.Validate();
builder.Services.AddSingleton(stability);
builder.Services.AddScoped<StabilityPolicy>();
builder.Services.AddSingleton<IConnectionMultiplexer>(services =>
{
    string? address = services.GetRequiredService<IConfiguration>().GetConnectionString("Garnet");
    if (string.IsNullOrWhiteSpace(address)) return null!;
    ConfigurationOptions options = ConfigurationOptions.Parse(address);
    options.AbortOnConnectFail = false;
    return ConnectionMultiplexer.Connect(options);
});
builder.Services.AddSingleton<DiagnosticBuffer>(services =>
    services.GetService<IConnectionMultiplexer>() is { } connection
        ? new DiagnosticBuffer(connection, services.GetRequiredService<StabilityOptions>(),
            services.GetRequiredService<ILogger<DiagnosticBuffer>>())
        : null!);
builder.Services.AddHostedService<IncidentEvidenceWorker>();
builder.Services.AddScoped(services => new TelemetryExports(
    services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>(),
    services.GetRequiredService<ICandidateObserver>(), services.GetRequiredService<IApplicationLogDelivery>(),
    services.GetRequiredService<ITraceTimelineSink>())
{
    Diagnostics = services.GetService<DiagnosticBuffer>()
});
builder.Services.AddScoped<ITraceTimelineSink, TraceTimelineSink>();
builder.Services.AddSingleton(services =>
{
    IConfigurationSection transport = services.GetRequiredService<IConfiguration>().GetSection("Vigiloom:Otlp:Transport");
    return new OtlpConcurrency(
        Math.Clamp(transport.GetValue("MaxConcurrentRequests", 8), 1, 32),
        Math.Clamp(transport.GetValue("MaxQueuedRequests", 192), 0, 512));
});
builder.Services.AddSingleton<IHealthTransitionSink, HealthTransitionDispatcher>();
builder.Services.AddSingleton<HealthRunner>();
builder.Services.AddScoped<HealthStore>();
builder.Services.AddScoped<SelfHealthRegistration>();
builder.Services.AddScoped<HealthStatusReader>();
builder.Services.AddScoped<HealthHistoryReader>();
builder.Services.AddScoped(services => new ServiceDetailsReader(
    services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>(),
    services.GetService<IApplicationLogOverview>())
{
    Diagnostics = services.GetService<DiagnosticBuffer>()
});
builder.Services.AddScoped(provider => new OutboxDispatcher(provider.GetRequiredService<IConfiguration>().GetConnectionString("Observability")
    ?? throw new InvalidOperationException("ConnectionStrings:Observability is required."), provider.GetServices<IOutboxHandler>(),
    provider.GetRequiredService<ILogger<OutboxDispatcher>>()));
builder.Services.AddHostedService<HealthWorker>();
builder.Services.AddHostedService<HealthPolicyWorker>();
builder.Services.AddHostedService<HealthExpiryWorker>();
builder.Services.AddHostedService<WorkDispatcher>();
if (builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    builder.Services.AddSchedulingReadiness(builder.Configuration);
    builder.Services.AddHangfire((services, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
        .UseSqlServerStorage(services.GetRequiredService<IConfiguration>().GetConnectionString("Scheduling")
            ?? throw new InvalidOperationException("ConnectionStrings:Scheduling is required."), SchedulingRegistration.StorageOptions(prepareSchema: false)));
    builder.Services.AddHttpClient("operations", (services, client) =>
        client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
    builder.Services.AddScoped<TelemetryRetentionCleanup>();
    builder.Services.AddScoped<MetricRollupMaterializer>();
    builder.Services.AddScoped<MetricWindowBackfill>();
    builder.Services.AddScoped<MetricRollupCoordinator>();
    builder.Services.AddScoped<ObservabilityRetentionJob>(); builder.Services.AddScoped<IObservabilityRetentionJob>(services => services.GetRequiredService<ObservabilityRetentionJob>());
    builder.Services.AddScoped<ObservabilityMetricRollupJob>(); builder.Services.AddScoped<IObservabilityMetricRollupJob>(services => services.GetRequiredService<ObservabilityMetricRollupJob>());
    builder.Services.AddHostedService<ObservabilityMaintenanceSchedule>();
    builder.Services.AddHangfireServer(options => { options.Queues = ["observability"]; options.IsLightweightServer = true; });
}
builder.Services.AddChangeSignals(builder.Configuration);
WebApplication? app = builder.Build();
app.MapHealthChecks("/health/ready").AllowAnonymous();
if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.MapWorkHistoryEndpoints();
ForwardedHeadersOptions? forwarded = TrustedProxyForwarding.Create(builder.Configuration);
if (forwarded is not null) app.UseForwardedHeaders(forwarded);
app.UseWhen(context => context.Request.Path.StartsWithSegments(OtlpHttpEndpoints.Prefix) ||
    context.Request.Path.StartsWithSegments(SelfOtlpEndpoints.Prefix), otlp =>
    otlp.Use(async (context, next) =>
    {
        try { await next(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception) when (!context.Response.HasStarted)
        {
            await OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "Telemetry receiver is unavailable; retry later.").ExecuteAsync(context);
            return;
        }
        if (!context.Response.HasStarted && context.Response.StatusCode >= 400 && context.Response.ContentLength is null)
            await OtlpResponse.Failure(context.Response.StatusCode, "Telemetry request was rejected.").ExecuteAsync(context);
    }));
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseMiddleware<OtlpTransportGuard>();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseApiChangeSignals();
app.MapGet("/internal/telemetry/source/identity", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { SourceId = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value });
}).RequireAuthorization("ServiceSource");
RouteGroupBuilder? internalApi = app.MapGroup("/internal/v1");
internalApi.MapGet("/stability/settings", (StabilityPolicy policy, CancellationToken token) => policy.ReadAsync(token));
internalApi.MapPut("/stability/settings", async (StabilitySettingsView input, StabilityPolicy policy, CancellationToken token) =>
{
    try { return await policy.SaveAsync(input, token) ? Results.NoContent() : Results.Conflict(); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
app.MapOtlpHttpEndpoints();
app.MapSelfOtlpEndpoints();
app.MapPost("/internal/v1/self-health", async (SelfHealthReport report, SelfSourceProvider selfSource,
    SelfCandidateObserver services, SelfHealthRegistration registration, HealthStore store, CancellationToken token) =>
{
    if (report.ReportId.Version != 7 || report.ObservedAt == default ||
        report.State is < HealthCheckObservationKind.Healthy or > HealthCheckObservationKind.Unhealthy) return Results.BadRequest();
    if (report.Dependencies is { } dependencies &&
        (dependencies.Length > Enum.GetValues<ServiceDependency>().Length ||
         dependencies.Any(check => check is null || !Enum.IsDefined(check.Dependency) || check.DurationMs < 0 ||
             check.Available && check.TimedOut) ||
         dependencies.DistinctBy(check => check.Dependency).Count() != dependencies.Length)) return Results.BadRequest();
    AuthenticatedSource source = await selfSource.GetAsync(token);
    CandidateObservation observation = await services.ObserveAsync(source, report.ServiceName, report.Environment, report.ServiceName, token);
    if (observation != CandidateObservation.AlreadyApproved) return Results.BadRequest();
    (Guid Id, DateTimeOffset? CreatedAt)? target = await registration.GetTargetAsync(source, report, token);
    if (target is null) return Results.NotFound();
    DateTimeOffset at = report.ObservedAt.ToUniversalTime();
    if (target.Value.CreatedAt is { } created && at < created) at = created;
    return await store.CommitPushAsync(target.Value.Id, source, report.ReportId, at,
        (Vigiloom.Observability.Domain.Health.HealthObservationKind)report.State, token, report.Dependencies)
        ? Results.NoContent() : Results.Conflict();
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));
app.MapPost("/api/v1/health-reports/{targetId:guid}", async (Guid targetId, PushHealthReport report, HttpContext context,
    HealthStore store, CancellationToken token) =>
{
    AuthenticatedSource? source = ServiceSourceCredentialHandler.FromPrincipal(context.User);
    if (source is null) return Results.Unauthorized();
    if (report.ReportId.Version != 7 || report.ObservedAt == default || report.State is < HealthCheckObservationKind.Healthy or > HealthCheckObservationKind.Unhealthy) return Results.BadRequest();
    return await store.CommitPushAsync(targetId, source, report.ReportId, report.ObservedAt.ToUniversalTime(),
        (Vigiloom.Observability.Domain.Health.HealthObservationKind)report.State, token)
        ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization("ServiceSource").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048));
app.MapPost("/api/v1/service-discovery/observations", (HttpContext context, ICandidateObserver candidates,
    ReceptionRejectionDiagnostics diagnostics, CancellationToken token) =>
    ServiceObservationEndpoint.ReceiveAsync(context, candidates, token, diagnostics))
    .RequireAuthorization("ServiceSource")
    .Accepts<Vigiloom.Contracts.Services.ServiceObservation>("application/json")
    .Produces(StatusCodes.Status413PayloadTooLarge)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(ServiceObservationEndpoint.MaximumBytes));
internalApi.MapGet("/observation-sources/{id:guid}/active", async (Guid id,
    IDbContextFactory<ServiceObservabilityDbContext> contexts, CancellationToken token) =>
{
    await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
    ApplicationSourceStatus? source = await db.Sources.AsNoTracking().Where(x => x.Id == id)
        .Select(x => new ApplicationSourceStatus(x.RevokedAt == null, x.Name, x.IsSelf, db.Services.Any(service => service.SourceId == x.Id))).SingleOrDefaultAsync(token);
    return Results.Ok(source ?? new ApplicationSourceStatus(false, null));
});
app.MapHealthReads();
app.MapServiceReads();
app.MapTelemetryHistoryEndpoints();
app.MapRetentionEndpoints();
app.MapSourceEndpoints();
app.MapGet("/" + OtlpNetworks.Path, OtlpNetworkSettings.ReadAsync);
app.MapPut("/" + OtlpNetworks.Path, OtlpNetworkSettings.SaveAsync);
internalApi.MapGet("/reception", async (ReceptionOverview overview, CancellationToken token, int page = 1) =>
    page is < 1 or > 200 ? Results.BadRequest() : Results.Ok(await overview.ListAsync(page, token)));
internalApi.MapPost("/reception/latest-by-service", async (Guid[] ids, ReceptionOverview overview, CancellationToken token) =>
{
    try { return Results.Ok(await overview.LatestByServiceAsync(ids, token)); }
    catch (ArgumentException) { return Results.BadRequest(); }
});
internalApi.MapGet("/reception/rejections", async (ReceptionRejectionReader reader, CancellationToken token) => Results.Ok(await reader.ListAsync(token)));

app.MapCollectorEndpoints();
app.MapHealthAdministration();
app.MapInstanceAdministration();
app.MapTraceQuota();
app.MapPublicObservation();
app.Run();

public partial class Program;
