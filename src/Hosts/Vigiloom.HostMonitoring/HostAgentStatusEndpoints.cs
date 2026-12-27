using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Application;

namespace Vigiloom.HostMonitoring;

internal static class HostAgentStatusEndpoints
{
    private static async Task<DeviceAgentOverview[]> BindingsAsync(HttpClient resources, Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await resources.PostAsJsonAsync("internal/v1/devices/agent-overview", ids, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DeviceAgentOverview[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resources returned an empty Agent overview.");
    }

    public static void MapHostAgentStatusEndpoints(this WebApplication app)
    {
        app.MapGet("/internal/v1/devices/{id:guid}/agent-status", ReadAsync);
        app.MapGet("/internal/v1/devices/{id:guid}/inventory-settings-status", ReadInventorySettingsAsync);
        app.MapGet("/internal/v1/devices/{id:guid}/agent-settings-status", ReadSettingsAsync);
        app.MapGet("/internal/v1/devices/{id:guid}/agent-queue-capacity-status", ReadCapacityAsync);
        app.MapGet("/internal/v1/devices/{id:guid}/agent-security-observation", async (Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
            return overview is null ? Results.NotFound() : Results.Ok(await monitoring.GetSecurityObservationAsync(overview.Device, overview.Registration, token));
        });
        app.MapGet("/internal/v1/devices/{id:guid}/virtual-machines", async (Guid id, Guid? vmId, int? hours,
            IHttpClientFactory clients, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
            if (overview is null) return Results.NotFound();
            VmOverview? result = await monitoring.ReadMachinesAsync(overview.Device, overview.Registration, vmId, hours ?? 1, token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });
        app.MapGet("/internal/v1/devices/{id:guid}/agent-log-status", async (Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
            if (overview is null) return Results.NotFound();
            HostLogStatusView? status = await monitoring.GetLogStatusAsync(overview.Device, overview.Registration, token);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });
        app.MapGet("/internal/v1/agent-connections/recent", async (IHttpClientFactory clients, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            using HttpClient resources = clients.CreateClient("resources");
            return Results.Ok(await monitoring.GetRecentAsync(ids => BindingsAsync(resources, ids, token), token));
        });
        app.MapPost("/internal/v1/agent-connections", async (Guid[] ids, IHttpClientFactory clients, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            using HttpClient resources = clients.CreateClient("resources");
            return Results.Ok(await monitoring.GetConnectionsAsync(await BindingsAsync(resources, ids, token), token));
        });
        app.MapPost("/internal/v1/agent-connections/snapshot", async (DeviceAgentOverview[] devices, HostAgentMonitoring monitoring, CancellationToken token) =>
        {
            if (devices.Length > DeviceOverviewPage.MaximumPageSize ||
                !devices.All(item => item?.Device is { DeviceId.Version: 7, Generation: >= 0 } &&
                    (item.Registration is null || item.Registration.Id.Version == 7)) ||
                devices.DistinctBy(item => item.Device.DeviceId).Count() != devices.Length)
                return Results.BadRequest();
            // The overview uses the Resources-owned binding for display only. Other Host entry points
            // still resolve the current authorization and enrollment state themselves.
            return Results.Ok(await monitoring.GetConnectionsAsync(devices, token));
        }).Produces<IReadOnlyDictionary<Guid, AgentConnectionStatus>>().Produces(StatusCodes.Status400BadRequest);
        app.MapGet("/api/v1/devices/{id:guid}/agent-status", ReadAsync).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<AgentConnectionStatus>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get Agent connectivity independently of device Ping");
        app.MapGet("/api/v1/devices/{id:guid}/agent-settings-status", ReadSettingsAsync).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<AgentSettingsStatus>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get the Agent's observed scheduling settings");
        app.MapGet("/api/v1/devices/{id:guid}/agent-queue-capacity-status", ReadCapacityAsync).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<AgentQueueCapacityStatus>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get the Agent's observed queue capacity");
        app.MapGet("/api/v1/devices/{id:guid}/integrity/settings-status", ReadIntegritySettingsAsync).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<IntegritySettingsStatus>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get the Agent's observed integrity settings");
        app.MapGet("/api/v1/devices/{id:guid}/inventory-settings-status", ReadInventorySettingsAsync).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<InventorySettingsStatus>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get the Agent's observed inventory settings");
    }

    private static async Task<IResult> ReadAsync(Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring, HttpContext context, CancellationToken token)
    {
        DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
        if (overview is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await monitoring.GetAsync(overview.Device, overview.Registration, token));
    }

    private static async Task<IResult> ReadSettingsAsync(Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring, HttpContext context, CancellationToken token)
    {
        DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
        if (overview is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await monitoring.GetSettingsStatusAsync(overview.Device, overview.Registration, token));
    }

    private static async Task<IResult> ReadCapacityAsync(Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring, HttpContext context, CancellationToken token)
    {
        DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
        if (overview is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await monitoring.GetQueueCapacityStatusAsync(overview.Device, overview.Registration, token));
    }

    private static async Task<IResult> ReadIntegritySettingsAsync(Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring,
        TimeProvider clock, HttpContext context, CancellationToken token)
    {
        DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
        if (overview is null) return Results.NotFound();
        SecurityObservation observation = await monitoring.GetSecurityObservationAsync(overview.Device, overview.Registration, token);
        IntegritySettingsSnapshot desired = await clients.CreateClient("security").GetFromJsonAsync<IntegritySettingsSnapshot>($"internal/v1/agent-settings/{id:D}/integrity", token)
            ?? throw new InvalidOperationException("Security returned empty integrity settings.");
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(AgentIntegritySettingsMonitoring.Evaluate(id, observation.Device, observation.Agent, desired, clock.GetUtcNow()));
    }

    private static async Task<IResult> ReadInventorySettingsAsync(Guid id, IHttpClientFactory clients, HostAgentMonitoring monitoring,
        TimeProvider clock, HttpContext context, CancellationToken token)
    {
        DeviceAgentOverview? overview = await ReadDeviceAsync(id, clients, token);
        if (overview is null) return Results.NotFound();
        SecurityObservation observation = await monitoring.GetSecurityObservationAsync(overview.Device, overview.Registration, token);
        InventorySettingsSnapshot desired = await clients.CreateClient("security").GetFromJsonAsync<InventorySettingsSnapshot>($"internal/v1/agent-settings/{id:D}/inventory", token)
            ?? throw new InvalidOperationException("Security returned empty inventory settings.");
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(AgentInventorySettingsMonitoring.Evaluate(id, observation.Device, observation.Agent, desired, clock.GetUtcNow()));
    }

    private static async Task<DeviceAgentOverview?> ReadDeviceAsync(Guid id, IHttpClientFactory clients, CancellationToken token)
    {
        HttpClient resources = clients.CreateClient("resources");
        using HttpResponseMessage deviceResponse = await resources.GetAsync($"internal/v1/devices/{id:D}/agent", token);
        if (deviceResponse.StatusCode == HttpStatusCode.NotFound) return null;
        deviceResponse.EnsureSuccessStatusCode();
        DeviceAgentState device = await deviceResponse.Content.ReadFromJsonAsync<DeviceAgentState>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resources returned an empty device.");
        AgentRegistrationSummary? registration = null;
        if (device.Eligible)
        {
            using HttpResponseMessage registrationsResponse = await resources.GetAsync($"internal/v1/devices/{id:D}/agents", token);
            if (registrationsResponse.StatusCode == HttpStatusCode.NotFound) return null;
            registrationsResponse.EnsureSuccessStatusCode();
            DeviceAgentRegistrations registrations = await registrationsResponse.Content.ReadFromJsonAsync<DeviceAgentRegistrations>(cancellationToken: token)
                ?? throw new InvalidOperationException("Resources returned empty Agent registrations.");
            registration = registrations.Agents.SingleOrDefault(x => x.RevokedAt is null && x.DeviceGeneration == device.Generation);
        }
        return new DeviceAgentOverview(device, registration);
    }
}
