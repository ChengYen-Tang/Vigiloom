extern alias HostMonitoring;

using System.Net;
using Microsoft.EntityFrameworkCore;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Authentication;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Vigiloom.Gateway.Tests;

[TestClass]
public sealed class AgentChannelTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task GatewayAuthenticatesOncePerRequestAndRejectsRevokedAgents()
    {
        CancellationToken token = TestContext.CancellationToken;
        Guid agent = Guid.CreateVersion7();
        IdentityHandler directory = new(agent, Guid.CreateVersion7());
        using WebApplicationFactory<HostMonitoring::Program> host = CreateApp(Guid.CreateVersion7(), "");
        using HttpClient direct = host.CreateClient();
        using WebApplicationFactory<Program> gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address", direct.BaseAddress!.ToString());
            web.ConfigureServices(services => services.AddHttpClient("GatewayAgent").ConfigurePrimaryHttpMessageHandler(() => directory));
        });
        using HttpClient client = gateway.CreateClient();
        const string path = "/api/v1/agent/identity";
        client.DefaultRequestHeaders.Authorization = new("Bearer", "first");
        client.DefaultRequestHeaders.Add(AgentForwarding.Header, "untrusted");
        AgentIdentityResponse? response = await client.GetFromJsonAsync<AgentIdentityResponse>(path, token);
        Assert.AreEqual(agent, response?.AgentId);
        Assert.AreEqual(1, directory.Calls);
        directory.Revoked = true;
        using HttpResponseMessage revoked = await client.GetAsync(path, token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.AreEqual(2, directory.Calls);
        direct.DefaultRequestHeaders.Authorization = new("Bearer", "invalid");
        direct.DefaultRequestHeaders.Add(AgentForwarding.Header, "untrusted");
        using HttpResponseMessage spoofed = await direct.GetAsync(path, token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, spoofed.StatusCode);
    }

    [TestMethod]
    public async Task BackplaneDeliversToAgentConnectedToAnotherInstance()
    {
        string? redis = Environment.GetEnvironmentVariable("VIGILOOM_TEST_REDIS");
        if (string.IsNullOrEmpty(redis)) Assert.Inconclusive("Set VIGILOOM_TEST_REDIS to run the multi-instance integration test.");
        Guid agent = Guid.CreateVersion7();
        using WebApplicationFactory<HostMonitoring::Program> first = CreateApp(agent, redis);
        using WebApplicationFactory<HostMonitoring::Program> second = CreateApp(agent, redis);
        using HttpClient firstClient = first.CreateClient();
        using HttpClient secondClient = second.CreateClient();
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using HubConnection connection = Connect(firstClient.BaseAddress!, "first");
        connection.On("UpdateAvailable", () => received.TrySetResult());
        await connection.StartAsync(TestContext.CancellationToken);
        // The handshake can finish before the hub subscribes this connection to the Agent group.
        Assert.AreEqual(401, await connection.InvokeCoreAsync<int>("Heartbeat", ["invalid", null], TestContext.CancellationToken));
        HostMonitoring::Vigiloom.HostMonitoring.AgentChangeHandler handler = new(
            second.Services.GetRequiredService<IHubContext<HostMonitoring::Vigiloom.HostMonitoring.AgentChannel>>(),
            second.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>());
        await handler.ExecuteAsync(new ServiceWork(nameof(AgentAssignmentChanged),
            JsonSerializer.Serialize(new AgentAssignmentChanged(agent, Guid.CreateVersion7()))), TestContext.CancellationToken);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    private static WebApplicationFactory<HostMonitoring::Program> CreateApp(Guid agent, string redis)
    {
        WebApplicationFactory<HostMonitoring::Program> app = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
        {
            web.UseUrls("http://127.0.0.1:0");
            web.UseSetting("RabbitMQ:Enabled", "false");
            web.UseSetting("Hangfire:Enabled", "false");
            web.UseSetting("ConnectionStrings:SignalR", redis);
            web.ConfigureServices(services => services.AddHttpClient("resources")
                .ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(agent, Guid.CreateVersion7())));
        });
        app.UseKestrel(0);
        return app;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GatewayForwardsAgentNotificationsAfterReconnect(bool useHttps)
    {
        Guid agent = Guid.CreateVersion7();
        using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
        {
            web.UseUrls("http://127.0.0.1:0");
            web.UseSetting("RabbitMQ:Enabled", "false");
            web.UseSetting("Hangfire:Enabled", "false");
            web.ConfigureServices(services => services.AddHttpClient("resources")
                .ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(agent, Guid.CreateVersion7())));
        });
        host.UseKestrel(0);
        using HttpClient hostClient = host.CreateClient();
        using RSA key = RSA.Create(2048);
        CertificateRequest certificateRequest = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        certificateRequest.CertificateExtensions.Add(names.Build());
        certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using X509Certificate2 generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        byte[] pfx = generated.Export(X509ContentType.Pfx);
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        using WebApplicationFactory<Program> gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = hostClient.BaseAddress!.ToString() })));
        gateway.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            if (useHttps) listen.UseHttps(certificate);
        }));
        using HttpClient gatewayClient = gateway.CreateClient();
        Uri gatewayAddress = new(gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        using HttpClient probe = new(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, errors) => peer is not null &&
                (errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) == 0 &&
                CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), certificate.GetCertHash(HashAlgorithmName.SHA256))
        });
        using HttpResponseMessage probeResult = await probe.GetAsync(new Uri(gatewayAddress, "/internal"), TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, probeResult.StatusCode);
        HostMonitoring::Vigiloom.HostMonitoring.AgentChangeHandler handler = new(
            host.Services.GetRequiredService<IHubContext<HostMonitoring::Vigiloom.HostMonitoring.AgentChannel>>(),
            host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>());
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? receipt = first;
        await using HubConnection connection = new HubConnectionBuilder().WithUrl(new Uri(gatewayAddress, "api/v1/agent/channel"), options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            options.AccessTokenProvider = () => Task.FromResult<string?>("first");
            options.WebSocketConfiguration = socket =>
            {
                socket.Proxy = null;
                socket.RemoteCertificateValidationCallback = Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate;
            };
        }).Build();
        connection.On("UpdateAvailable", () => receipt.TrySetResult());
        await connection.StartAsync(TestContext.CancellationToken);
        Assert.AreEqual(401, await connection.InvokeCoreAsync<int>("Heartbeat", ["invalid", null], TestContext.CancellationToken));
        await NotifyAsync();
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await connection.StopAsync(TestContext.CancellationToken);
        receipt = second;
        await connection.StartAsync(TestContext.CancellationToken);
        Assert.AreEqual(401, await connection.InvokeCoreAsync<int>("Heartbeat", ["invalid", null], TestContext.CancellationToken));
        await NotifyAsync();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        return;

        Task NotifyAsync() => handler.ExecuteAsync(new ServiceWork(nameof(AgentAssignmentChanged),
            JsonSerializer.Serialize(new AgentAssignmentChanged(agent, Guid.CreateVersion7()))), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task AuthenticatedAgentReceivesOnlyItsOwnNotification()
    {
        Guid agent = Guid.CreateVersion7();
        Guid other = Guid.CreateVersion7();
        using WebApplicationFactory<HostMonitoring::Program> app = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
        {
            web.UseUrls("http://127.0.0.1:0");
            web.UseSetting("RabbitMQ:Enabled", "false");
            web.UseSetting("Hangfire:Enabled", "false");
            web.ConfigureServices(services => services.AddHttpClient("resources")
                .ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(agent, other)));
        });
        app.UseKestrel(0);
        using HttpClient http = app.CreateClient();
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource scanReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource wrongAgent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using HubConnection first = Connect(http.BaseAddress!, "first");
        await using HubConnection second = Connect(http.BaseAddress!, "second");
        first.On("UpdateAvailable", () => received.TrySetResult());
        first.On("ScanAvailable", () => scanReceived.TrySetResult());
        second.On("UpdateAvailable", () => wrongAgent.TrySetResult());
        await first.StartAsync(TestContext.CancellationToken);
        await second.StartAsync(TestContext.CancellationToken);
        HostMonitoring::Vigiloom.HostMonitoring.AgentChangeHandler handler = new(
            app.Services.GetRequiredService<IHubContext<HostMonitoring::Vigiloom.HostMonitoring.AgentChannel>>(),
            app.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>());
        Guid device = Guid.CreateVersion7();
        await handler.ExecuteAsync(new ServiceWork(nameof(AgentDeviceChanged),
            JsonSerializer.Serialize(new AgentDeviceChanged(device, [1]))), TestContext.CancellationToken);
        await handler.ExecuteAsync(new ServiceWork(nameof(AgentRegistrationChanged),
            JsonSerializer.Serialize(new AgentRegistrationChanged(agent, device, true))), TestContext.CancellationToken);
        await handler.ExecuteAsync(new ServiceWork(nameof(AgentAssignmentChanged),
            JsonSerializer.Serialize(new AgentAssignmentChanged(agent, Guid.CreateVersion7()))), TestContext.CancellationToken);
        await handler.ExecuteAsync(new ServiceWork(nameof(YaraScanChanged), JsonSerializer.Serialize(new YaraScanChanged(agent))), TestContext.CancellationToken);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        await scanReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(wrongAgent.Task.IsCompleted);

        await using HubConnection rejected = Connect(http.BaseAddress!, "invalid");
        await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(async () => await rejected.StartAsync(TestContext.CancellationToken));
    }

    private static HubConnection Connect(Uri address, string credential) => new HubConnectionBuilder()
        .WithUrl(new Uri(address, "api/v1/agent/channel"), options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            options.AccessTokenProvider = () => Task.FromResult<string?>(credential);
        }).Build();

    private sealed class IdentityHandler(Guid agent, Guid other) : HttpMessageHandler
    {
        public bool Revoked { get; set; }
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Revoked) return new(HttpStatusCode.Unauthorized);
            AgentCredentialCommand? command = await request.Content!.ReadFromJsonAsync<AgentCredentialCommand>(cancellationToken: token);
            Guid id = command?.Credential switch { "first" => agent, "second" => other, _ => Guid.Empty };
            return id == Guid.Empty ? new(HttpStatusCode.Unauthorized) : new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RegisteredAgentIdentity(id, Guid.CreateVersion7(), 1))
            };
        }
    }
}
