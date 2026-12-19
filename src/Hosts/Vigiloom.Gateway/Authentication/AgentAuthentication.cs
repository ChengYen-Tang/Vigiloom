using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Gateway.Authentication;

internal sealed class AgentAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IHttpClientFactory clients, IConfiguration configuration) : RemoteBearerAuthentication(options, logger, encoder, clients)
{
    public const string SchemeName = "GatewayAgent";
    private readonly string? legacyIdentityPath = configuration["Vigiloom:Gateway:AgentIdentityAddress"] is { } address &&
        !string.IsNullOrWhiteSpace(address) ? address.TrimEnd('/') + "/api/v1/agent/identity" : null;
    protected override string ClientName => SchemeName;
    protected override string IdentityPath => legacyIdentityPath ?? "internal/v1/agents/authenticate";

    protected override HttpRequestMessage CreateRequest(AuthenticationHeaderValue? authorization) => legacyIdentityPath is not null
        ? base.CreateRequest(authorization)
        : new(HttpMethod.Post, IdentityPath)
        {
            Content = JsonContent.Create(new AgentCredentialCommand(authorization?.Parameter))
        };

    protected override async Task<Claim[]?> ReadIdentityAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (legacyIdentityPath is not null)
        {
            AgentIdentityResponse? agent = await response.Content.ReadFromJsonAsync<AgentIdentityResponse>(cancellationToken: token);
            return agent is not null && agent.AgentId != Guid.Empty && agent.DeviceId != Guid.Empty
                ? Claims(agent.AgentId, agent.DeviceId) : null;
        }
        RegisteredAgentIdentity? identity = await response.Content.ReadFromJsonAsync<RegisteredAgentIdentity>(cancellationToken: token);
        if (identity is not { AgentId.Version: 7, DeviceId.Version: 7, DeviceGeneration: >= 0 }) return null;
        Context.Items[typeof(RegisteredAgentIdentity)] = identity;
        return Claims(identity.AgentId, identity.DeviceId);
    }

    private static Claim[] Claims(Guid agentId, Guid deviceId) =>
        [new(ClaimTypes.NameIdentifier, agentId.ToString("D")), new("vigiloom:device-id", deviceId.ToString("D"))];
}
