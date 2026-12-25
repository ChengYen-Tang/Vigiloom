extern alias GatewayHost;
extern alias MonitoringHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.Application.AgentIdentity;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Capacity;

internal sealed class AgentTraffic : IAsyncDisposable
{
    private readonly WebApplicationFactory<MonitoringHost::Program> host;
    private WebApplicationFactory<GatewayHost::Program>? gateway;
    private HttpClient? client;
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly string[] credentials;
    private readonly string resources;
    private readonly MetricTraffic? telemetry;

    public AgentTraffic(string connection, string address, int count, MetricTraffic? telemetry, string? operations = null)
    {
        resources = address;
        this.telemetry = telemetry;
        credentials = new string[count];
        Identities = new RegisteredAgentIdentity[count];
        Dictionary<string, string?> settings = new()
        {
            ["ConnectionStrings:HostMonitoring"] = connection,
            ["Services:Resources:Url"] = resources
        };
        if (operations is not null) settings["Services:Operations:Url"] = operations;
        host = ProbeServer.Start<MonitoringHost::Program>(settings, keys: keys);
    }

    public RegisteredAgentIdentity[] Identities { get; }

    public void Register(ResourcesDbContext db, Device device, int index)
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        Guid id = Guid.CreateVersion7();
        db.Agents.Add(new RegisteredAgent
        {
            Id = id, DeviceId = device.Id, DeviceGeneration = device.AgentAuthorizationGeneration,
            Verifier = SHA256.HashData(secret), CreatedAt = device.CreatedAt
        });
        Identities[index] = new(id, device.Id, device.AgentAuthorizationGeneration);
        credentials[index] = AgentCredentials.Encode("vla", id, secret);
    }

    public void Start()
    {
        Dictionary<string, string?> settings = new()
        {
            ["Services:Resources:Url"] = resources,
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host:Address"] = ProbeServer.Address(host.Services)
        };
        foreach (string endpoint in new[] { "heartbeat", "queue-session", "batches" })
        {
            string route = $"ReverseProxy:Routes:agent-{endpoint}:";
            settings[route + "ClusterId"] = "host-monitoring";
            settings[route + "AuthorizationPolicy"] = "GatewayAgent";
            settings[route + "Match:Path"] = "/api/v1/agent/" + endpoint;
            settings[route + "Match:Methods:0"] = "POST";
        }
        telemetry?.Configure(settings);
        gateway = ProbeServer.Start<GatewayHost::Program>(settings, keys: keys);
        telemetry?.Connect(ProbeServer.Client(gateway));
        client = ProbeServer.Client(gateway);
        client.Timeout = TimeSpan.FromSeconds(20);
    }

    public Task BeginAsync(int index, Guid epoch, CancellationToken token) =>
        SendAsync(index, "queue-session", JsonContent.Create(new AgentQueueSessionRequest(null, epoch)), token);

    public Task HeartbeatAsync(int index, AgentHeartbeatReport heartbeat, CancellationToken token) =>
        SendAsync(index, "heartbeat", JsonContent.Create(heartbeat), token);

    public Task UploadAsync(int index, byte[] bytes, CancellationToken token, HttpStatusCode expected = HttpStatusCode.NoContent) =>
        SendAsync(index, "batches", new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }, token, expected);

    public Task ExpectUnauthorizedAsync(AgentHeartbeatReport heartbeat, CancellationToken token) =>
        SendAsync(0, "heartbeat", JsonContent.Create(heartbeat), token, HttpStatusCode.Unauthorized);

    private async Task SendAsync(int index, string endpoint, HttpContent payload, CancellationToken token,
        HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/agent/" + endpoint) { Content = payload };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials[index]);
        using HttpResponseMessage response = await client!.SendAsync(request, token);
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"Agent {endpoint} returned {response.StatusCode}.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            client?.Dispose();
            if (gateway is not null) await gateway.DisposeAsync();
        }
        finally { await host.DisposeAsync(); }
    }
}
