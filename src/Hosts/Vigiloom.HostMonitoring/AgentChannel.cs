using System.Security.Claims;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;

namespace Vigiloom.HostMonitoring;

public sealed class AgentChannel(IHttpClientFactory clients, AgentHeartbeatLimits limits) : Hub
{
    public static string Group(Guid agentId) => $"agent:{agentId:D}";
    public static string DeviceGroup(Guid deviceId) => $"agent-device:{deviceId:D}";

    public async Task<AgentSettingsSnapshot?> ReadSettings(string credential)
    {
        CancellationToken token = Context.ConnectionAborted;
        HttpContext? context = Context.GetHttpContext();
        if (context?.Items[typeof(RegisteredAgentIdentity)] is not RegisteredAgentIdentity connected) return null;
        using System.Threading.RateLimiting.RateLimitLease slot = await limits.AcquireSlotAsync(token);
        if (!slot.IsAcquired) return null;
        using System.Threading.RateLimiting.RateLimitLease lease = await limits.AcquireAsync(connected.AgentId.ToString("D"), token);
        if (!lease.IsAcquired) return null;

        using HttpResponseMessage response = await clients.CreateClient("resources").PostAsJsonAsync(
            "internal/v1/agents/authenticate", new AgentCredentialCommand(credential), token);
        if (!response.IsSuccessStatusCode) return null;
        RegisteredAgentIdentity? identity = await response.Content.ReadFromJsonAsync<RegisteredAgentIdentity>(cancellationToken: token);
        if (identity is null || identity.AgentId != connected.AgentId || identity.DeviceId != connected.DeviceId ||
            identity.DeviceGeneration != connected.DeviceGeneration) return null;
        HostAgentConfiguration settings = context.RequestServices.GetRequiredService<HostAgentConfiguration>();
        return await settings.GetForAgentAsync(identity, token);
    }

    public async Task<int> Heartbeat(string credential, AgentHeartbeatReport? report)
    {
        CancellationToken token = Context.ConnectionAborted;
        string? agentId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (agentId is null) return StatusCodes.Status401Unauthorized;
        using System.Threading.RateLimiting.RateLimitLease slot = await limits.AcquireSlotAsync(token);
        if (!slot.IsAcquired) return StatusCodes.Status429TooManyRequests;
        using System.Threading.RateLimiting.RateLimitLease lease = await limits.AcquireAsync(agentId, token);
        if (!lease.IsAcquired) return StatusCodes.Status429TooManyRequests;
        if (report is not null && JsonSerializer.SerializeToUtf8Bytes(report).Length > AgentHeartbeatEndpoint.MaximumBytes)
            return StatusCodes.Status413PayloadTooLarge;
        if (report is not null && !report.IsValid()) return StatusCodes.Status400BadRequest;
        try
        {
            using HttpResponseMessage response = await clients.CreateClient("resources").PostAsJsonAsync("internal/v1/agents/authenticate", new AgentCredentialCommand(credential), token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return StatusCodes.Status401Unauthorized;
            response.EnsureSuccessStatusCode();
            RegisteredAgentIdentity? identity = await response.Content.ReadFromJsonAsync<RegisteredAgentIdentity>(cancellationToken: token);
            if (identity is null || identity.AgentId.Version != 7 || identity.DeviceId.Version != 7 || identity.DeviceGeneration < 0 || identity.AgentId.ToString("D") != agentId)
                return StatusCodes.Status401Unauthorized;
            HostHeartbeat heartbeat = Context.GetHttpContext()!.RequestServices.GetRequiredService<HostHeartbeat>();
            return await heartbeat.RecordAsync(identity, report, token) switch
            {
                AgentIdentityStatus.Success => StatusCodes.Status204NoContent,
                AgentIdentityStatus.Conflict => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status401Unauthorized
            };
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !token.IsCancellationRequested)
        { return StatusCodes.Status503ServiceUnavailable; }
    }

    public override async Task OnConnectedAsync()
    {
        if (!Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out Guid agentId))
        {
            Context.Abort();
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(agentId));
        if (Context.GetHttpContext()?.Items[typeof(RegisteredAgentIdentity)] is RegisteredAgentIdentity identity)
            await Groups.AddToGroupAsync(Context.ConnectionId, DeviceGroup(identity.DeviceId));
        await base.OnConnectedAsync();
    }
}
