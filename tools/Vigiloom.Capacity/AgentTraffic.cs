extern alias GatewayHost;
extern alias MonitoringHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.Application.AgentIdentity;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Capacity;

internal sealed class AgentTraffic : IAsyncDisposable
{
    private readonly List<WebApplicationFactory<MonitoringHost::Program>> hosts = [];
    private readonly List<WorkloadPool> extraPools = [];
    private readonly List<ChannelCounter> counters = [];
    private WebApplicationFactory<GatewayHost::Program>? gateway;
    private HttpClient? client;
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly string[] credentials;
    private readonly string resources;
    private readonly MetricTraffic? telemetry;

    public AgentTraffic(string connection, string address, int count, MetricTraffic? telemetry, string? operations = null, bool countChannels = false)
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
        if (countChannels) counters.Add(new());
        hosts.Add(ProbeServer.Start<MonitoringHost::Program>(settings, keys: keys, filter: counters.FirstOrDefault()));
    }

    public RegisteredAgentIdentity[] Identities { get; }

    // A separate connection pool and Kestrel application per extra Host replica.
    public void AddReplica(string database)
    {
        WorkloadPool pool = new(database, $"channels-{hosts.Count + 1}");
        extraPools.Add(pool);
        ChannelCounter counter = new();
        counters.Add(counter);
        hosts.Add(ProbeServer.Start<MonitoringHost::Program>(new()
        {
            ["ConnectionStrings:HostMonitoring"] = pool.ConnectionString,
            ["Services:Resources:Url"] = resources
        }, keys: keys, filter: counter));
    }

    public int[] ConnectionsByHost() => counters.Select(counter => counter.Reset()).ToArray();

    private sealed class ChannelCounter : IStartupFilter
    {
        private int connections;
        public int Reset() => Interlocked.Exchange(ref connections, 0);
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                if (context.Request.Path == "/api/v1/agent/channel")
                    Interlocked.Increment(ref connections);
                await call(context);
            });
            next(app);
        };
    }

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
            ["ReverseProxy:Clusters:host-monitoring:Destinations:host:Address"] = ProbeServer.Address(hosts[0].Services)
        };
        for (int i = 1; i < hosts.Count; i++)
            settings[$"ReverseProxy:Clusters:host-monitoring:Destinations:host-{i}:Address"] = ProbeServer.Address(hosts[i].Services);
        foreach (string endpoint in new[] { "heartbeat", "queue-session", "batches" })
        {
            string route = $"ReverseProxy:Routes:agent-{endpoint}:";
            settings[route + "ClusterId"] = "host-monitoring";
            settings[route + "AuthorizationPolicy"] = "GatewayAgent";
            settings[route + "Match:Path"] = "/api/v1/agent/" + endpoint;
            settings[route + "Match:Methods:0"] = "POST";
        }
        settings["ReverseProxy:Routes:agent-channel:ClusterId"] = "host-monitoring";
        settings["ReverseProxy:Routes:agent-channel:Match:Path"] = "/api/v1/agent/channel/{**remainder}";
        settings["ReverseProxy:Routes:agent-channel:Order"] = "-25";
        telemetry?.Configure(settings);
        gateway = ProbeServer.Start<GatewayHost::Program>(settings, keys: keys);
        telemetry?.Connect(ProbeServer.Client(gateway));
        client = ProbeServer.Client(gateway);
        client.Timeout = TimeSpan.FromSeconds(20);
    }

    public HubConnection CreateChannel(int index) => new HubConnectionBuilder()
        .WithUrl(new Uri(client!.BaseAddress!, "/api/v1/agent/channel"), options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            options.AccessTokenProvider = () => Task.FromResult<string?>(credentials[index]);
        }).Build();

    public async Task<int> SendOnChannelAsync(HubConnection channel, int index, AgentHeartbeatReport report, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return await channel.InvokeAsync<int>("Heartbeat", credentials[index], report, timeout.Token);
    }

    public async Task ExpectRejectedChannelAsync(int index, CancellationToken token)
    {
        using ClientWebSocket attempt = new();
        attempt.Options.CollectHttpResponseDetails = true;
        attempt.Options.SetRequestHeader("Authorization", "Bearer " + credentials[index]);
        UriBuilder uri = new(client!.BaseAddress!) { Scheme = "ws", Path = "/api/v1/agent/channel" };
        try { await attempt.ConnectAsync(uri.Uri, token); }
        catch (WebSocketException) when (attempt.HttpStatusCode == HttpStatusCode.Unauthorized) { return; }
        throw new InvalidOperationException("A revoked credential opened a new WebSocket.");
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
        finally
        {
            try { await Task.WhenAll(hosts.Select(host => host.DisposeAsync().AsTask())); }
            finally { foreach (WorkloadPool pool in extraPools) pool.Dispose(); }
        }
    }
}
