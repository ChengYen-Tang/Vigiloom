using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Http.Connections;
using Vigiloom.Agent.Core.Identity;

namespace Vigiloom.Agent.Hosting;

/// <summary>Receives work notifications; durable work remains on the server.</summary>
internal sealed class AgentConnectionWorker(IConfiguration configuration, AgentWorkNotifications notifications, AgentHeartbeatConnection heartbeats,
    TimeProvider clock, ILogger<AgentConnectionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            string? directory = configuration["Vigiloom:Agent:StateDirectory"];
            string? server = configuration["Vigiloom:Agent:Server"];
            if (!string.IsNullOrWhiteSpace(directory) && Uri.TryCreate(server, UriKind.Absolute, out Uri? uri))
            {
                try
                {
                    IdentityVault vault = new(directory);
                    string? credential = await IdentityClient.ReadMachineCredentialAsync(vault, uri, stoppingToken);
                    if (credential is not null)
                    {
                        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        await using HubConnection connection = new HubConnectionBuilder()
                            .WithUrl(new Uri(new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"), "api/v1/agent/channel"), options =>
                            {
                                options.Transports = HttpTransportType.WebSockets;
                                options.SkipNegotiation = true;
                                options.AccessTokenProvider = () => Task.FromResult<string?>(credential);
                                options.WebSocketConfiguration = socket => socket.RemoteCertificateValidationCallback = Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate;
                            })
                            .Build();
                        connection.On("UpdateAvailable", notifications.NotifyUpdate);
                        connection.On("ScanAvailable", notifications.NotifyScan);
                        connection.On("SettingsChanged", notifications.NotifySettings);
                        connection.Closed += _ => { disconnected.TrySetResult(); return Task.CompletedTask; };
                        await connection.StartAsync(stoppingToken);
                        heartbeats.Set(connection, new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"), credential);
                        notifications.NotifyUpdate();
                        notifications.NotifyScan();
                        notifications.NotifySettings();
                        try { await disconnected.Task.WaitAsync(stoppingToken); }
                        finally { heartbeats.Clear(connection); }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    logger.LogWarning("Agent notification connection unavailable: {ErrorType}.", error.GetType().Name);
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
