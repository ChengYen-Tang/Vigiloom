using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Persistence;
using Vigiloom.Resources;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Resources.AgentPackages;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.Application.AgentPackages;
using Vigiloom.Resources.Application.AgentIdentity;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Resources.Publication;
using Vigiloom.Resources.DeploymentLinks;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Operations;
using Vigiloom.Resources.Application.Retention;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi(options =>
{
    options.ShouldInclude = description => description.RelativePath?.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase) == true;
    options.AddDocumentTransformer<PublicApiOpenApi>();
    options.AddOperationTransformer<PublicApiOpenApiOperation>();
});
builder.AddVigiloomSelfTelemetry("Vigiloom.Resources");
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness<ResourcesDbContext>>("database", timeout: DependencyReadiness.Timeout);
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddOptions<IdentityOptions>();
builder.Services.AddAntiforgery();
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
EventTopology eventTopology = VigiloomEventTopology.Create(builder.Configuration);
builder.Services.AddVigiloomEvents(eventTopology);
builder.Services.AddScoped<EventAuditWriter>();
builder.Services.AddScoped<InstanceDeploymentCleanup>();
builder.Services.AddScoped<NetworkInventory>();
builder.Services.AddHttpClient("network-inventory", client =>
{
    client.BaseAddress = new Uri((builder.Configuration["Services:Security:Url"] ?? "http://vigiloom-security").TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddVigiloomEventReceiver<ResourceEvents>(
    VigiloomEventTopology.For(eventTopology, builder.Configuration, VigiloomEventTopology.Resources));
builder.Services.AddScoped(_ => new WorkHistoryRetention(builder.Configuration.GetConnectionString("Resources")
    ?? throw new InvalidOperationException("ConnectionStrings:Resources is required.")));
builder.Services.AddScoped<ResourceWork>();
builder.Services.AddScoped(provider => new OutboxDispatcher(provider.GetRequiredService<IConfiguration>().GetConnectionString("Resources")
    ?? throw new InvalidOperationException("ConnectionStrings:Resources is required."), provider.GetServices<IOutboxHandler>(),
    provider.GetRequiredService<ILogger<OutboxDispatcher>>()));
builder.Services.AddHostedService<WorkDispatcher>();
builder.Services.AddModuleSqlServer<ResourcesDbContext>(
    _ => builder.Configuration.GetConnectionString("Resources")
        ?? throw new InvalidOperationException("ConnectionStrings:Resources is required."), "resources", pooled: true);
builder.Services.AddModuleSqlServer<ResourceDeploymentLinksDbContext>(
    _ => builder.Configuration.GetConnectionString("Resources")
        ?? throw new InvalidOperationException("ConnectionStrings:Resources is required."), "resources", pooled: true,
    migrationHistory: ResourceDeploymentLinksDbContext.MigrationHistory);
builder.Services.AddServiceDiscovery();
builder.Services.AddHttpClient("agent-installation-identity", (services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<ResourceDeploymentLinks>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"]
        ?? "http://vigiloom-observability").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<DevicePingSource>();
builder.Services.AddScoped<PingCatalog>();
builder.Services.AddScoped<DeviceAgentSource>();
builder.Services.AddScoped<EsxiCatalog>();
builder.Services.AddScoped<GroupMembersReader>();
builder.Services.AddScoped<ServiceGroupsReader>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<DeviceManagement>();
builder.Services.AddScoped<DeviceDeletion>();
builder.Services.AddScoped<DeviceAuditFeed>();
builder.Services.AddScoped<DeviceAuditRetention>();
builder.Services.AddScoped<ResourcesAuditRetention>();
builder.Services.AddScoped<DeviceChangeOutbox>();
builder.Services.AddScoped<GroupManagement>();
builder.Services.AddScoped<GroupAuditOutbox>();
builder.Services.AddScoped<ServiceGroupManagement>();
builder.Services.AddScoped<ApplicationDiscovery>();
builder.Services.AddScoped<ApplicationRegistration>();
builder.Services.AddScoped<SelfServiceRegistration>();
builder.Services.AddScoped<ApplicationLifecycle>();
builder.Services.AddScoped<ApplicationCatalog>();
builder.Services.AddScoped<PackageCatalog>();
builder.Services.AddScoped<AgentInstallerStore>();
builder.Services.AddSingleton<DependencyCache>();
builder.Services.AddHttpClient(nameof(DependencyCache), client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Vigiloom");
    client.Timeout = TimeSpan.FromMinutes(2);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });
builder.Services.AddHttpClient<IPackageRuntimeUsage, PackageRuntimeUsage>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<IHostAgentVersion, HostAgentVersion>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<AgentAssignments>();
builder.Services.AddScoped<AgentPackageAccess>();
builder.Services.AddScoped<AgentRegistration>();
builder.Services.AddScoped<PublishedPolicies>();
builder.Services.AddScoped<PublicationSettingsManager>();
builder.Services.AddHttpClient<GitHubAgentReleases>(client =>
{
    client.BaseAddress = new Uri("https://api.github.com/");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Vigiloom");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<IPackageLibraryTransport>(services =>
{
    string? directory = services.GetRequiredService<IConfiguration>()["Vigiloom:AgentPackages:CachePath"];
    if (string.IsNullOrWhiteSpace(directory))
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData)) throw new InvalidOperationException("Set Vigiloom:AgentPackages:CachePath.");
        directory = Path.Combine(localData, "Vigiloom", "agent-packages");
    }
    return new PackageLibraryTransport(directory);
});
builder.Services.AddChangeSignals(builder.Configuration);
WebApplication? app = builder.Build();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapPost("/internal/v1/audit/retention/count", async (AuditRetentionRequest request, ResourcesAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero ? Results.BadRequest() : Results.Ok(await retention.CountAsync(request, token)));
app.MapPost("/internal/v1/audit/retention/delete", async (AuditRetentionRequest request, ResourcesAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero || request.BatchSize is < 1 or > 500 ? Results.BadRequest() : Results.Ok(await retention.DeleteAsync(request, token)));
if (app.Environment.IsDevelopment()) app.MapOpenApi();
ForwardedHeadersOptions? forwardedHeaders = TrustedProxyForwarding.Create(builder.Configuration);
if (forwardedHeaders is not null) app.UseForwardedHeaders(forwardedHeaders);
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseApiChangeSignals();
app.MapWorkHistoryEndpoints();
app.MapPost("/internal/v1/devices/audit", async (OperationAuditQuery query, DeviceAuditFeed feed, CancellationToken token) =>
    AuditFeedLimits.Valid(query) ? Results.Ok(await feed.QueryAsync(query, token)) : Results.BadRequest());
RouteGroupBuilder? internalApi = app.MapGroup("/internal/v1");
internalApi.MapGet("/application-services/{id:guid}/deployments", async (Guid id, ResourceDeploymentLinks links, CancellationToken token, int page = 1) =>
    await links.ListAsync(id, page, token) is { } result ? Results.Ok(result) : Results.NotFound());
internalApi.MapPost("/application-services/{id:guid}/deployments", (Guid id, CreateDeploymentLinkCommand command, ResourceDeploymentLinks links, CancellationToken token) =>
    links.CreateAsync(id, command, token));
internalApi.MapPost("/application-services/{id:guid}/deployments/{linkId:guid}/end", (Guid id, Guid linkId, EndDeploymentLinkCommand command, ResourceDeploymentLinks links, CancellationToken token) =>
    links.EndAsync(id, linkId, command, token));
internalApi.MapPost("/resource-names", ResourceNameReader.ReadAsync);
internalApi.MapPost("/resource-names/monitoring", ResourceNameReader.ReadMonitoringAsync);
internalApi.MapPingCatalog();
internalApi.MapGet("/esxi/targets/{id:guid}", async (Guid id, EsxiCatalog source, CancellationToken token) =>
    await source.ExistsAsync(id, token) ? Results.NoContent() : Results.NotFound());
internalApi.MapGet("/esxi/targets", (Guid? after, EsxiCatalog source, CancellationToken token) =>
    source.ActiveEsxiAsync(after, token));
internalApi.MapPost("/esxi/targets/{id:guid}/verify", async (Guid id, [Microsoft.AspNetCore.Mvc.FromBody] byte[] version,
    EsxiCatalog source, CancellationToken token) =>
    version.Length == 8 && await source.CurrentEsxiAsync(id, version, token) ? Results.NoContent() : Results.NotFound());
internalApi.MapPost("/ping-targets/verify", async (PingTargetVerification target, bool? statusOnly, DevicePingSource source, CancellationToken token) =>
{
    if (statusOnly == true) return await source.IsCurrentAsync(target, token) ? Results.NoContent() : Results.NotFound();
    return await source.VerifyAsync(target, token) is { } context ? Results.Ok(context) : Results.NotFound();
});
internalApi.MapPost("/ping-targets/verify-batch", async (PingTargetVerification[] targets, DevicePingSource source, CancellationToken token) =>
    targets.Length is > 0 and <= PingTargetVerification.MaximumBatchSize &&
        targets.All(target => target is { DeviceId.Version: 7, Version.Length: 8, Target.Length: > 0 and <= 253 })
        ? Results.Ok(await source.CurrentPositionsAsync(targets, token))
        : Results.BadRequest())
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024))
    .Produces<int[]>()
    .Produces(StatusCodes.Status400BadRequest);
internalApi.MapGet("/devices/{id:guid}/monitoring-context", (Guid id, DevicePingSource source, CancellationToken token) => source.GetContextAsync(id, token));
internalApi.MapGet("/devices/{id:guid}/agent", async (Guid id, DeviceAgentSource source, CancellationToken token) =>
    await source.GetAsync(id, token) is { } device ? Results.Ok(device) : Results.NotFound());
internalApi.MapGet("/groups/{id:guid}/members", async (Guid id, GroupMembersReader source, CancellationToken token) =>
    await source.GetAsync(id, token) is { } members ? Results.Ok(members) : Results.NotFound());
internalApi.MapGet("/groups/self/members", async (GroupMembersReader source, CancellationToken token) =>
    await source.GetSelfAsync(token) is { } members ? Results.Ok(members) : Results.NotFound());
internalApi.MapGet("/application-services/{id:guid}/groups", (Guid id, ServiceGroupsReader source, CancellationToken token) =>
    source.ReadAsync(id, token));
internalApi.MapGet("/publications/groups/{id:guid}", async (Guid id, PublishedPolicies policies, CancellationToken token) =>
    await policies.GroupAsync(id, token) is { } policy ? Results.Ok(policy) : Results.NotFound());
internalApi.MapGet("/publications/groups/{id:guid}/summary", async (Guid id, PublishedPolicies policies, CancellationToken token) =>
    await policies.GroupSummaryAsync(id, token) is { } group ? Results.Ok(group) : Results.NotFound());
internalApi.MapGet("/publications/groups", async (string? search, int? page, PublishedPolicies policies, CancellationToken token) =>
    page is < 1 or > 1000 ? Results.BadRequest() : Results.Ok(await policies.GroupsAsync(search, page ?? 1, token)));
internalApi.MapGet("/publications/devices", async (string? search, int? page, Guid? groupId, PublishedPolicies policies, CancellationToken token) =>
    page is < 1 or > 1000 ? Results.BadRequest() : Results.Ok(await policies.DevicesAsync(search, page ?? 1, groupId, token)));
internalApi.MapGet("/publications/services", async (string? search, int? page, Guid? groupId, PublishedPolicies policies, CancellationToken token) =>
    page is < 1 or > 1000 ? Results.BadRequest() : Results.Ok(await policies.ServicesAsync(search, page ?? 1, groupId, token)));
internalApi.MapPost("/publications/devices/lookup", async (Guid[] ids, PublishedPolicies policies, CancellationToken token) =>
    ids.Length > 50 || ids.Distinct().Count() != ids.Length ? Results.BadRequest() : Results.Ok(await policies.LookupDevicesAsync(ids, token)));
internalApi.MapGet("/publications/devices/{id:guid}", async (Guid id, PublishedPolicies policies, CancellationToken token) =>
    await policies.DeviceAsync(id, token) is { } policy ? Results.Ok(policy) : Results.NotFound());
internalApi.MapGet("/publications/services/{id:guid}", async (Guid id, PublishedPolicies policies, CancellationToken token) =>
    await policies.ServiceAsync(id, token) is { } policy ? Results.Ok(policy) : Results.NotFound());
internalApi.MapInternalDeviceManagement();
internalApi.MapInternalPublicationManagement();
internalApi.MapInternalGroupManagement();
internalApi.MapInternalPackages();
internalApi.MapInternalAgentRegistration();
internalApi.MapPost("/application-candidates/observe", async (ApplicationObservation request, ApplicationDiscovery discovery, CancellationToken token) =>
{
    try { return Results.Ok(await discovery.ObserveAsync(request, token)); }
    catch (ApplicationDiscoveryBusyException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
});
internalApi.MapPost("/self-services/register", async (ApplicationObservation request, SelfServiceRegistration registration, CancellationToken token) =>
    await registration.RegisterAsync(request, token) is { } id ? Results.Ok(id) : Results.BadRequest());
internalApi.MapPost("/application-services/{id:guid}/state", async (Guid id, ApplicationStateChange request, ApplicationLifecycle lifecycle, CancellationToken token) =>
    Results.Ok(await lifecycle.ChangeAsync(id, request, token)));
internalApi.MapGet("/application-services", async (int? page, ApplicationCatalog catalog, CancellationToken token) =>
    page is < 1 or > 1000 ? Results.BadRequest() : Results.Ok(await catalog.ListAsync(page ?? 1, token)));
internalApi.MapPost("/application-services", async (RegisterApplicationRequest request, ApplicationRegistration registration, CancellationToken token) =>
{
    try { return await registration.RegisterAsync(request, token) is { } result ? Results.Ok(result) : Results.Conflict(); }
    catch (ArgumentException) { return Results.BadRequest(); }
    catch (ApplicationDiscoveryBusyException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
});
internalApi.MapGet("/application-services/{id:guid}", async (Guid id, ApplicationCatalog catalog, CancellationToken token) =>
    await catalog.GetAsync(id, token) is { } service ? Results.Ok(service) : Results.NotFound());
app.MapDeviceManagement();
app.MapGroupManagement();
app.MapAgentEnrollment();
app.MapAgentManagement();
app.MapPublicationManagement();
app.Run();

public partial class Program;
