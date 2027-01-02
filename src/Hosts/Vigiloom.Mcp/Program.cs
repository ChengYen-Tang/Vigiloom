using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.Activity;
using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Clients.Security;
using Vigiloom.Infrastructure.Clients.Applications;
using Vigiloom.Infrastructure.Clients.Packages;
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using Vigiloom.Infrastructure.Clients.Network;
using ModelContextProtocol.AspNetCore;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Mcp;
using Vigiloom.Mcp.Tools;
using Vigiloom.Mcp.Tools.Virtualization;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddVigiloomSelfTelemetry("Vigiloom.Mcp");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHealthChecks().AddCheck<IdentityReadiness>("identity");
builder.Services.AddServiceDiscovery();
builder.Services.AddResourceClients();
builder.Services.AddOverviewClients();
builder.Services.AddPlatformClients();
builder.Services.AddActivityClients();
builder.Services.AddManagementClients();
builder.Services.AddSecurityClients();
builder.Services.AddApplicationsClients();
builder.Services.AddPackagesClients();
builder.Services.AddHostMonitoringClients();
builder.Services.AddNetworkClients();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("web", client =>
{
    string address = builder.Configuration["Services:Web:Url"]
        ?? throw new InvalidOperationException("Services:Web:Url is required.");
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
  .AddServiceDiscovery();
builder.Services.AddHttpClient("installers", client =>
{
    string address = builder.Configuration["Services:Resources:Url"]
        ?? throw new InvalidOperationException("Services:Resources:Url is required.");
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(100);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
  .AddServiceDiscovery();
builder.Services.AddHttpClient(TokenAuthentication.SchemeName, (provider, client) =>
{
    string address = provider.GetRequiredService<IConfiguration>()["Services:Identity:Url"]
        ?? throw new InvalidOperationException("Services:Identity:Url is required.");
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
  .AddServiceDiscovery();
builder.Services.AddAuthentication(TokenAuthentication.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TokenAuthentication>(TokenAuthentication.SchemeName, _ => { });
builder.Services.AddAuthorization();
builder.Services.AddMcpServer(options => options.ServerInstructions = GuideCatalog.Instructions)
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .AddAuthorizationFilters()
    .WithResources(GuideCatalog.Resources)
    .WithTools<DeviceTools>()
    .WithTools<NetworkTools>()
    .WithTools<PingSettingsTools>()
    .WithTools<SpeedSettingsTools>()
    .WithTools<HostTools>()
    .WithTools<VirtualizationTools>()
    .WithTools<LogSourceTools>()
    .WithTools<AgentPolicyTools>()
    .WithTools<MetricThresholdTools>()
    .WithTools<InboxTools>()
    .WithTools<PublicationTools>()
    .WithTools<PublishedTools>()
    .WithTools<PackageTools>()
    .WithTools<ApplicationTools>()
    .WithTools<InventoryTools>()
    .WithTools<FindingTools>()
    .WithTools<EventTools>()
    .WithTools<ScanTools>()
    .WithTools<IntegrityTools>()
    .WithTools<ApplicationManagementTools>()
    .WithTools<HealthTools>()
    .WithTools<PlatformTools>()
    .WithTools<LineTools>()
    .WithTools<RetentionTools>()
    .WithTools<IntelligenceTools>()
    .WithTools<RuleTools>()
    .WithTools<OverviewTools>()
    .WithTools<ExportTools>()
    .WithTools<FileTools>()
    .WithTools<ScheduleTools>()
    .WithTools<GroupTools>();
builder.Services.PostConfigure<ModelContextProtocol.Server.McpServerOptions>(ToolCatalog.GroupTools);

WebApplication app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthChecks("/health/ready");
app.MapFileTransfers();
app.MapMcp("/mcp").RequireAuthorization();
app.Run();

public partial class Program;
