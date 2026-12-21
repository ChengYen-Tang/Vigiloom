using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Web.Workspace;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.AgentPackages;
using Vigiloom.Web.AgentVersions;
using Hangfire.SqlServer;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Web.SpeedTests;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Localization;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Contracts.Operations;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.BuildingBlocks.Retention;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Web.Components;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Api;
using MudBlazor.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Web.Scheduling;
using Vigiloom.Web.Diagnostics;
using Vigiloom.Web.Groups;
using Vigiloom.Contracts.Resources;
using Hangfire;
using Hangfire.Dashboard;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.AddVigiloomSelfTelemetry("Vigiloom.Web");

// Keep malformed minimal-API requests as 400 responses in Development as well as Production.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
builder.Services.AddLocalization();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents()
    .AddAuthenticationStateSerialization();
builder.Services.AddModuleSqlServer<SchedulingDbContext>(_ => SchedulingRegistration.Connection(builder.Configuration), "scheduling");
builder.Services.AddHttpClient<Vigiloom.Web.LogQuota.TraceQuotaAccess>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();

builder.Services.AddHttpClient<Vigiloom.Web.Operations.AuditRetentionAccess>((services, client) =>
{
    string? address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"];
    client.BaseAddress = new Uri((string.IsNullOrWhiteSpace(address) ? "http://localhost" : address).TrimEnd('/') + "/");
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Diagnostics.RemoteDeviceAuditFeed>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteHostAuditFeed>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Diagnostics.DashboardAuditRetention>();
builder.Services.AddScoped<AuditFeedReader>();
builder.Services.AddScoped<Vigiloom.Web.Diagnostics.AgentIdentityAuditFeed>();
builder.Services.AddScoped<IdentityAuditReader>();
builder.Services.AddHangfire((_, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
    .UseSqlServerStorage(SchedulingRegistration.HangfireConnection(builder.Configuration), SchedulingRegistration.StorageOptions(prepareSchema: false)));
builder.Services.AddScoped<Vigiloom.Web.Scheduling.DashboardAuditStore>();
builder.Services.AddScoped<Vigiloom.Web.Scheduling.SchedulingAuditFeed>();
if (!string.IsNullOrWhiteSpace(builder.Configuration["Services:Operations:Url"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Services:Web:Url"]) && builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    builder.Services.AddScoped<Vigiloom.Web.Scheduling.LegacyWorkerRetirement>();
    builder.Services.AddHostedService<Vigiloom.Web.Scheduling.SchedulerCutover>();
}
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddScoped<Vigiloom.Web.Operations.LineManagement>();
builder.Services.AddHttpClient<Vigiloom.Web.Operations.RemoteLine>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Operations:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddVigiloomIdentity();
builder.Services.AddScoped<AccountLogin>();
builder.Services.AddScoped<CredentialManagement>();
builder.Services.AddScoped<AccountManagement>();
builder.Services.AddScoped<AccountPasswordOperations>();
builder.Services.AddScoped<TwoFactorSettings>();
builder.Services.AddVigiloomIdentityCredentialClient();
builder.Services.AddVigiloomIdentityCookieClient();
builder.Services.AddHttpClient<RemoteWorkspaceIdentity>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteCookieValidator>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemotePasswordLogin>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteCredentialManagement>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteAccountManagement>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteAccountPasswordOperations>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteTwoFactorSettings>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddHttpClient<RemoteIdentityAuditReader>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Identity:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .AddServiceDiscovery();
builder.Services.AddScoped<IApiCredentialValidation>(services => services.GetRequiredService<RemoteApiCredentialValidation>());
builder.Services.AddMudServices();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<Vigiloom.Web.Devices.RemoteDeviceManagement>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IDeviceManagement>(services => services.GetRequiredService<Vigiloom.Web.Devices.RemoteDeviceManagement>());
builder.Services.AddHttpClient<Vigiloom.Web.Groups.RemoteGroupManagement>((services, client) =>
{
    string? url = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"];
    if (!string.IsNullOrWhiteSpace(url)) client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IGroupManagement>(services => services.GetRequiredService<Vigiloom.Web.Groups.RemoteGroupManagement>());
builder.Services.AddHttpClient<Vigiloom.Web.Events.RemoteResourceNames>((services, client) =>
{
    string? url = services.GetRequiredService<IConfiguration>()["Services:Resources:Url"];
    if (!string.IsNullOrWhiteSpace(url)) client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(3);
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Events.EventTimelineReader>();
builder.Services.AddScoped<Vigiloom.Web.Operations.AuditQueryReader>();
builder.Services.AddHttpClient<Vigiloom.Web.Operations.RemoteAuditQuery>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Operations:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Events.RemoteTimelineReader>((services, client) =>
{
    string? url = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"];
    if (!string.IsNullOrWhiteSpace(url)) client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Events.EventTimelineAudit>();
builder.Services.AddHttpClient<RemoteServiceMembership>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IServiceMembership>(services => services.GetRequiredService<RemoteServiceMembership>());
builder.Services.AddHttpClient<Vigiloom.Web.ServiceDetails.RemoteDeploymentLinks>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.ServiceDetails.IDeploymentLinks>(services => services.GetRequiredService<Vigiloom.Web.ServiceDetails.RemoteDeploymentLinks>());
builder.Services.AddHttpClient<Vigiloom.Web.AgentVersions.RemoteAgentRegistration>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentRegistration>(services => services.GetRequiredService<Vigiloom.Web.AgentVersions.RemoteAgentRegistration>());
builder.Services.AddScoped<IMachineAgentIdentity>(services => services.GetRequiredService<Vigiloom.Web.AgentVersions.RemoteAgentRegistration>());
builder.Services.AddHttpClient<Vigiloom.Web.ServiceDetails.TelemetryRetentionAccess>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.ReceptionManagement>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.CollectorManagement>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.ApplicationRegistrationClient>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.HealthAdmin>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.InstanceManagement>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Services.RemoteApplicationManagement>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Services.IApplicationManagement>(services => services.GetRequiredService<Vigiloom.Web.Services.RemoteApplicationManagement>());
builder.Services.AddHttpClient<Vigiloom.Web.Services.SourceManagement>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>((services, client) =>
{
    string? url = services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"];
    if (!string.IsNullOrWhiteSpace(url)) client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Devices.IAgentStatusReader>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>());
builder.Services.AddScoped<Vigiloom.Contracts.Devices.IAgentOverviewReader>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>());
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteHostMetrics>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IHostMetricHistory>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteHostMetrics>());
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteHostThresholds>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IHostMetricThresholds>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteHostThresholds>());
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteAgentSettings>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentSettings>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentSettings>());
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentQueueCapacitySettings>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentSettings>());
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentMetricSettings>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentSettings>());
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteHostLogSettings>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IHostLogConfiguration>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteHostLogSettings>());
builder.Services.AddHttpClient<Vigiloom.Web.AgentPackages.RemoteAgentPackageQuery>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentPackageQuery>(services => services.GetRequiredService<Vigiloom.Web.AgentPackages.RemoteAgentPackageQuery>());
builder.Services.AddHttpClient<Vigiloom.Web.AgentVersions.RemoteAgentAssignments>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentAssignments>(services => services.GetRequiredService<Vigiloom.Web.AgentVersions.RemoteAgentAssignments>());
builder.Services.AddScoped<Vigiloom.Web.AgentVersions.YaraScanAccess>();
builder.Services.AddHttpClient("yara-public", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient("security", (services, client) =>
{
    string address = services.GetRequiredService<IConfiguration>()["Services:Security:Url"] ?? "http://vigiloom-security";
    client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentVersionClient, Vigiloom.Web.AgentVersions.ServerAgentVersionClient>();
builder.Services.AddHttpClient<Vigiloom.Web.AgentPackages.RemoteAgentPackageLibrary>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentPackageLibrary>(services => services.GetRequiredService<Vigiloom.Web.AgentPackages.RemoteAgentPackageLibrary>());
builder.Services.AddHttpClient<Vigiloom.Web.AgentPackages.RemoteAgentReleases>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IHostLogMonitoring>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>());
builder.Services.AddHttpClient<Vigiloom.Web.LogQuota.LogQuotaReader>((services, client) =>
{
    string? address = services.GetRequiredService<IConfiguration>()["Services:Operations:Url"];
    client.BaseAddress = new Uri((string.IsNullOrWhiteSpace(address) ? "http://localhost" : address).TrimEnd('/') + "/");
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.HostLogEvidenceReader>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Operations:Url"] ?? "http://vigiloom-operations").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteHostLogs>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Operations:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IHostLogHistory>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteHostLogs>());
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteInboxSettings>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentInboxSettings>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteInboxSettings>());
builder.Services.AddScoped<IAgentReplayPolicy>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteInboxSettings>());
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentQueueCapacityStatusReader>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>());
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IAgentSettingsStatusReader>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentStatus>());
builder.Services.AddScoped<Vigiloom.Web.AgentVersions.IntegritySettingsAccess>();
builder.Services.AddScoped<Vigiloom.Web.AgentVersions.InventorySettingsAccess>();
builder.Services.AddScoped<Vigiloom.Contracts.Notifications.INotificationReader, Vigiloom.Web.Operations.OperationsNotificationReader>();
builder.Services.AddHttpClient<Vigiloom.Web.Operations.RemoteNotificationReader>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Operations:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteInventoryStatus>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.AgentVersions.RemoteAgentOwnership>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IDeviceInventoryAgent>(services => services.GetRequiredService<Vigiloom.Web.AgentVersions.RemoteAgentOwnership>());
builder.Services.AddScoped<IAgentOwnerResolver>(services => services.GetRequiredService<Vigiloom.Web.AgentVersions.RemoteAgentOwnership>());
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.InventoryAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IntegrityAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.DetectionAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.VulnerabilityAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.BaselineAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IntelligenceStatusAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IntelligencePublicationAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IntelligenceSettingsAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.CustomBaselineAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IntelligenceImportAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.SigmaRuleAccess>();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.SigmaEvidenceAccess>();
builder.Services.AddHttpClient<Vigiloom.Web.HostMonitoring.RemoteAgentReceiver>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:HostMonitoring:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<IAgentReceiverMonitoring>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.RemoteAgentReceiver>());
builder.Services.AddScoped<PlatformStatus>();
builder.Services.AddScoped<Vigiloom.Web.Diagnostics.JobOverview>();
builder.Services.AddHttpClient<Vigiloom.Web.Diagnostics.RemoteJobOverview>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Operations:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Network.RemotePingAdministration>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Network.IPingSettings>(services => services.GetRequiredService<Vigiloom.Web.Network.RemotePingAdministration>());
builder.Services.AddScoped<Vigiloom.Contracts.Network.IPingRetentionSettings>(services => services.GetRequiredService<Vigiloom.Web.Network.RemotePingAdministration>());
builder.Services.AddHttpClient<Vigiloom.Web.Network.RemotePingStatusReader>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.Network.IPingStatusReader>(services => services.GetRequiredService<Vigiloom.Web.Network.RemotePingStatusReader>());
builder.Services.AddScoped<Vigiloom.Contracts.Network.IPingHistoryClient, Vigiloom.Web.Network.ServerPingHistoryClient>();
builder.Services.AddScoped<ISpeedHistoryClient, ServerSpeedHistoryClient>();
builder.Services.AddHttpClient<Vigiloom.Web.SpeedTests.RemoteSpeedAdministration>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Contracts.SpeedTests.ISpeedSettings>(services => services.GetRequiredService<Vigiloom.Web.SpeedTests.RemoteSpeedAdministration>());
builder.Services.AddScoped<Vigiloom.Contracts.SpeedTests.ISpeedRetentionSettings>(services => services.GetRequiredService<Vigiloom.Web.SpeedTests.RemoteSpeedAdministration>());
builder.Services.AddScoped<Vigiloom.Contracts.SpeedTests.ISpeedCancellation>(services => services.GetRequiredService<Vigiloom.Web.SpeedTests.RemoteSpeedAdministration>());
builder.Services.AddHttpClient<Vigiloom.Web.Network.RemotePingHistory>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.SpeedTests.RemoteSpeedHistory>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.ServerHostMonitoringClient>();
builder.Services.AddScoped<Vigiloom.Contracts.Agent.IHostMonitoringClient>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.ServerHostMonitoringClient>());
builder.Services.AddScoped<Vigiloom.Web.HostMonitoring.IHostPerformanceReader>(services => services.GetRequiredService<Vigiloom.Web.HostMonitoring.ServerHostMonitoringClient>());
builder.Services.AddScoped<Vigiloom.Contracts.Vulnerabilities.IVulnerabilityClient, Vigiloom.Web.HostMonitoring.ServerVulnerabilityClient>();
builder.Services.AddScoped<Vigiloom.Web.ServiceDetails.ApplicationWorkspaceReader>();
builder.Services.AddHttpClient<Vigiloom.Web.ServiceDetails.ServiceQueries>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<WorkspaceIdentityService>();
builder.Services.AddScoped<IWorkspaceIdentityClient, ServerWorkspaceIdentityClient>();
builder.Services.AddScoped<Vigiloom.Web.Workspace.WorkspaceOverviewReader>();
builder.Services.AddScoped<Vigiloom.Web.Workspace.WorkspaceAlertHistory>();
builder.Services.AddScoped<IWorkspaceOverviewClient, Vigiloom.Web.Workspace.ServerWorkspaceOverviewClient>();
builder.Services.AddScoped<Vigiloom.Web.Publishing.PublicReader>();
builder.Services.AddHttpClient<Vigiloom.Web.Publishing.RemotePublicationManagement>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Publishing.RemotePublicReader>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Resources:Url"]
        ?? throw new InvalidOperationException("Services:Resources:Url is required when using remote publication or the network service.")).TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddHttpClient<Vigiloom.Web.Publishing.RemoteNetworkPublicClient>((services, client) =>
    client.BaseAddress = new Uri(services.GetRequiredService<IConfiguration>()["Services:Network:Url"]!.TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Publishing.PublicServiceHistoryReader>();
builder.Services.AddHttpClient<Vigiloom.Web.Publishing.PublicObservationClient>((services, client) =>
    client.BaseAddress = new Uri((services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] ?? "http://localhost").TrimEnd('/') + "/"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).AddServiceDiscovery();
builder.Services.AddScoped<Vigiloom.Web.Publishing.PublicDeviceHistoryReader>();
builder.Services.AddScoped<Vigiloom.Web.Publishing.DeviceHistoryPreviewReader>();
builder.Services.AddSingleton<Vigiloom.Web.Publishing.PublicHistoryAdmission>();
builder.Services.AddSingleton<Vigiloom.Web.Publishing.PublicStreamAdmission>();
builder.Services.AddScoped<Vigiloom.Web.Publishing.PublicationPreviewReader>();
builder.Services.AddScoped<Vigiloom.Contracts.Publishing.IPublicationClient, Vigiloom.Web.Publishing.ServerPublicationClient>();
builder.Services.AddScoped<Vigiloom.Contracts.Publishing.IPublicStatusClient, Vigiloom.Web.Publishing.ServerPublicStatusClient>();
builder.Services.AddSingleton<Vigiloom.Web.Publishing.PublicStatusAdmission>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.Headers.RetryAfter = "60";
        if (context.HttpContext.Request.Path.StartsWithSegments("/api"))
        {
            context.HttpContext.Response.ContentType = "application/problem+json";
            await context.HttpContext.Response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too Many Requests",
                Extensions = { ["code"] = "too_many_requests" }
            }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken);
        }
        else await context.HttpContext.Response.WriteAsync("請求過於頻繁，請稍後再試。", cancellationToken);
    };
    options.AddPolicy("identity-setup", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("identity-login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Clamp(builder.Configuration.GetValue("Vigiloom:Authentication:RequestsPerMinute", 30), 1, 1000),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("api-client", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Clamp(builder.Configuration.GetValue("Vigiloom:Authentication:ApiRequestsPerMinute", 300), 1, 10000),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));

});
builder.Services.AddOpenApi(options => options.AddDocumentTransformer<ApiOpenApi>());
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    context.ProblemDetails.Extensions.TryAdd("code", context.ProblemDetails.Status switch
    {
        400 => "bad_request",
        401 => "unauthorized",
        403 => "forbidden",
        404 => "not_found",
        409 => "conflict",
        410 => "expired",
        413 => "payload_too_large",
        429 => "too_many_requests",
        503 => "service_unavailable",
        _ => "request_failed"
    }));
bool separateScheduling = builder.Configuration.GetConnectionString("Scheduling") is { Length: > 0 } scheduling &&
    scheduling != builder.Configuration.GetConnectionString("Vigiloom");
builder.Services.AddHealthChecks()
    .AddDbContextCheck<SchedulingDbContext>(name: separateScheduling ? "database" : "scheduling-database", tags: ["platform"]);
if (separateScheduling) builder.Services.AddSchedulingReadiness(builder.Configuration);

builder.Services.AddChangeSignals(builder.Configuration, listen: true);
WebApplication? app = builder.Build();

if (!string.IsNullOrWhiteSpace(app.Configuration["Services:Network:Url"]) && string.IsNullOrWhiteSpace(app.Configuration["Services:Resources:Url"]))
    throw new InvalidOperationException("Services:Resources:Url is required when Services:Network:Url is configured.");

ForwardedHeadersOptions? forwardedHeaders = TrustedProxyForwarding.Create(builder.Configuration);
if (forwardedHeaders is not null) app.UseForwardedHeaders(forwardedHeaders);

// Shared monitoring pages can contain account-specific or revocable publication data.
app.Use(async (HttpContext context, RequestDelegate next) =>
{
    Vigiloom.Web.Components.Layout.StreamingPanel.IdentifyRefresh(context);
    if (context.Request.Path == "/" || context.Request.Path == "/workspace" ||
        context.Request.Path.StartsWithSegments("/devices") || context.Request.Path.StartsWithSegments("/services") ||
        context.Request.Path.StartsWithSegments("/status"))
        context.Response.Headers.CacheControl = "no-store";
    await next(context);
});

// API errors must not be rewritten as a Blazor HTML page.
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api"), api =>
{
    api.Use(async (context, next) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        await next();
    });
    api.UseExceptionHandler();
    api.UseStatusCodePages();
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), web =>
        web.UseExceptionHandler("/Error", createScopeForErrors: true));
    app.UseHsts();
}

app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/admin/jobs") &&
    !context.Request.Path.Equals("/settings/agent-packages/trust", StringComparison.OrdinalIgnoreCase) &&
    !(context.Request.Path.StartsWithSegments("/settings/intelligence") && context.Request.Path.Value?.EndsWith("/offline-import", StringComparison.OrdinalIgnoreCase) == true), web =>
    web.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseRouting();
const string defaultCulture = "zh-TW";
string[] supportedCultures = ["en", defaultCulture, "zh-Hans"];
app.UseRequestLocalization(new RequestLocalizationOptions()
    .SetDefaultCulture(defaultCulture)
    .AddSupportedCultures(supportedCultures)
    .AddSupportedUICultures(supportedCultures));
app.MapGet("/culture/set", (string? culture, string? returnUrl, HttpContext context) =>
{
    string? selected = Array.Find(supportedCultures, name => name.Equals(culture, StringComparison.OrdinalIgnoreCase));
    if (selected is null) return Results.BadRequest();
    context.Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName,
        CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(selected)),
        new CookieOptions { IsEssential = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, MaxAge = TimeSpan.FromDays(365) });
    string destination = returnUrl is { Length: > 0 } && returnUrl[0] == '/' &&
        (returnUrl.Length == 1 || returnUrl[1] is not ('/' or '\\')) ? returnUrl : "/";
    return Results.LocalRedirect(destination);
}).AllowAnonymous();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/workspace") || context.Request.Path.StartsWithSegments("/settings") || context.Request.Path.StartsWithSegments("/devices") || context.Request.Path.StartsWithSegments("/groups") || context.Request.Path.StartsWithSegments("/speed-tests") || context.Request.Path.StartsWithSegments("/api/v1/public") || context.Request.Path.StartsWithSegments("/api/v1/admin/publications"))
        context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseAuthorization();
app.UseApiChangeSignals();
app.UseAntiforgery();
app.Use(async (HttpContext context, RequestDelegate next) =>
{
    await next(context);
    if (!HttpMethods.IsPost(context.Request.Method) || context.Response.StatusCode is < 200 or >= 400 ||
        !context.User.IsInRole(WorkspaceAccess.Administrator)) return;
    ChangeArea area = WorkspaceChanges.EditedArea(context.Request.Path);
    // Schedule saves redirect. Validation failures and retention previews render the form again.
    if (area is ChangeArea.PingSettings or ChangeArea.SpeedSettings && context.Response.StatusCode < 300) return;
    if (area != ChangeArea.None) context.RequestServices.GetRequiredService<ChangeSignals>().Mark(area);
});

// Resolve storage only for an authorized Dashboard request; liveness and public assets do not depend on SQL.
((IApplicationBuilder)app).Map("/admin/jobs", dashboard =>
{
    dashboard.UseMiddleware<DashboardGuard>();
    dashboard.Run(async context =>
    {
        DashboardOptions options = new() { AppPath = "/settings/jobs", Authorization = [new AdministratorDashboardFilter()] };
        AspNetCoreDashboardMiddleware middleware = new(_ => Task.CompletedTask,
            context.RequestServices.GetRequiredService<JobStorage>(), options,
            context.RequestServices.GetRequiredService<Hangfire.Dashboard.RouteCollection>(), finalizeWhenNotFound: true);
        await middleware.Invoke(context);
    });
});

// Liveness reports the Web process, not whether dependencies are reachable.
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapAccountEndpoints();
app.MapPublicationEndpoints();
app.MapGet("/status", (HttpRequest request) => Results.LocalRedirect("/" + request.QueryString)).AllowAnonymous();
app.MapGet("/status/devices", (HttpRequest request) => Results.LocalRedirect("/devices" + request.QueryString)).AllowAnonymous();
app.MapGet("/status/services", (HttpRequest request) => Results.LocalRedirect("/services" + request.QueryString)).AllowAnonymous();
app.MapGet("/status/devices/{id:guid}", (Guid id, HttpRequest request) =>
    Results.LocalRedirect($"/devices/{id:D}" + request.QueryString)).AllowAnonymous();
app.MapGet("/status/services/{id:guid}", (Guid id, HttpRequest request) => Results.LocalRedirect(
    Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("/services" + request.QueryString, "history", id.ToString("D")))).AllowAnonymous();
app.MapAgentEndpoints();
app.MapAgentPackageUiEndpoints();
app.MapIntelligenceEndpoints();
app.MapEventTimelineEndpoints();
app.MapIntelligenceOfflineUiEndpoints();
app.MapServiceDiscoveryEndpoints();
app.MapLineSettingsEndpoints();
app.MapTelemetryHistoryEndpoints();
app.MapTelemetryRetentionEndpoints();
app.MapPost("/internal/v1/dashboard-audit/retention/count", async (AuditRetentionRequest request, Vigiloom.Web.Diagnostics.DashboardAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero ? Results.BadRequest() : Results.Ok(await retention.CountAsync(request.Cutoff, token)));
app.MapPost("/internal/v1/dashboard-audit/retention/delete", async (AuditRetentionRequest request, Vigiloom.Web.Diagnostics.DashboardAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero || request.BatchSize is < 1 or > 500 ? Results.BadRequest() : Results.Ok(await retention.DeleteAsync(request.Cutoff, request.BatchSize, token)));
app.MapServiceDetailsEndpoints();
app.MapServiceInstanceEndpoints();
app.MapHealthTargetEndpoints();
app.MapLogQuotaEndpoints();
app.MapOperationAuditEndpoints();
app.MapPlatformStatusEndpoints();
app.MapGet("/api/v1/workspace/changes", WorkspaceChanges.Stream)
    .RequireAuthorization(AccessPolicies.MonitoringRead).ExcludeFromDescription();
app.MapGet("/api/v1/workspace/session", BrowserSession.Read)
    .RequireAuthorization(AccessPolicies.MonitoringRead).ExcludeFromDescription();
app.MapGet("/api/v1/workspace/identity", async (HttpContext context, WorkspaceIdentityService service, CancellationToken token) =>
    (await service.GetAsync(context.User, token)) is { } identity ? Results.Ok(identity) : Results.Unauthorized())
    .RequireAuthorization(AccessPolicies.MonitoringRead).Produces<WorkspaceIdentity>().ProducesProblem(401).ProducesProblem(403)
    .WithSummary("Get the current monitoring user's identity");
app.MapGet("/api/v1/workspace/overview", async (Guid? groupId, bool? includeGroups, HttpContext context, Vigiloom.Web.Workspace.WorkspaceOverviewReader overview, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        if (groupId is Guid id && id.Version != 7) return Results.BadRequest();
        return Results.Ok(await overview.ReadAsync(token, groupId, includeGroups ?? true));
    }).RequireAuthorization(AccessPolicies.MonitoringRead).RequireRateLimiting("api-client").Produces<WorkspaceOverview>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
    .WithSummary("Get the monitoring workspace overview");
app.MapGet("/api/v1/access", (HttpContext context) => TypedResults.Ok(new ApiClientAccessResponse(
    context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value,
    context.User.FindAll("scope").Select(claim => claim.Value).ToArray())))
    .RequireAuthorization("ApiClientRead").RequireRateLimiting("api-client")
    .ProducesProblem(401).ProducesProblem(403).ProducesProblem(429).WithSummary("Inspect the authenticated API client's scopes");
// Only public build assets bypass the session lookup. Pages and APIs still run the full pipeline.
app.MapStaticAssets().ShortCircuit();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(Vigiloom.Web.Client._Imports).Assembly);

app.Run();

// Exposes the entry point to WebApplicationFactory without executing an external server.
public partial class Program;
