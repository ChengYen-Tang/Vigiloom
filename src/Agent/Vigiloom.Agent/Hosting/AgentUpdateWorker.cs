using System.Net.Sockets;
using System.Runtime.InteropServices;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Updates;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting;

/// <summary>Polls the desired Agent version and sends it to the local updater when configured.</summary>
internal sealed class AgentUpdateWorker(AgentVersionClient client, AgentSettingsRuntime settings, IConfiguration configuration,
    TimeProvider clock, ILogger<AgentUpdateWorker> logger, AgentWorkNotifications? notifications = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? previousStatus = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            string? directory = configuration["Vigiloom:Agent:StateDirectory"];
            string? server = configuration["Vigiloom:Agent:Server"];
            string? socket = configuration["Vigiloom:Agent:UpdaterSocket"];
            string? pipe = configuration["Vigiloom:Agent:UpdaterPipe"];
            string? rid = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64 && !string.IsNullOrWhiteSpace(socket)
                ? "linux-x64" : OperatingSystem.IsWindows() && pipe == WindowsUpdaterClient.PipeName
                    ? RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "win-x64", Architecture.X86 => "win-x86", _ => null }
                    : null;
            if (rid is not null && !string.IsNullOrWhiteSpace(directory) &&
                Uri.TryCreate(server, UriKind.Absolute, out Uri? uri))
            {
                try
                {
                    IdentityVault vault = new(directory);
                    AgentVersionFetch fetched = await client.GetAsync(vault, uri, stoppingToken);
                    string? status = fetched.Status.ToString();
                    if (fetched.Status is AgentVersionFetchStatus.NoAssignment or AgentVersionFetchStatus.Available)
                    {
                        bool incompatible = fetched.Target is { } target && !AgentPlatform.CanRun(rid, AgentPlatform.Detect(), target.RuntimeIdentifier);
                        UpdateHandoff? handoff = await client.CreateHandoffAsync(vault, uri, fetched, stoppingToken, incompatible);
                        // A changed runtime configuration must not send an old target or credential.
                        if (handoff is not null && directory == configuration["Vigiloom:Agent:StateDirectory"] &&
                            server == configuration["Vigiloom:Agent:Server"] && socket == configuration["Vigiloom:Agent:UpdaterSocket"] &&
                            pipe == configuration["Vigiloom:Agent:UpdaterPipe"])
                        {
                            if (OperatingSystem.IsLinux()) status = (await LinuxUpdaterClient.SubmitAsync(socket!, handoff, stoppingToken)).ToString();
                            else if (OperatingSystem.IsWindows()) status = (await WindowsUpdaterClient.SubmitAsync(handoff, stoppingToken)).ToString();
                            if (incompatible) status = "IncompatiblePlatform";
                        }
                        else status = "IdentityChanged";
                    }
                    if (status != previousStatus)
                    {
                        logger.LogInformation("Agent update handoff status: {Status}.", status);
                        previousStatus = status;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error) when (error is IOException or SocketException or UnauthorizedAccessException or ArgumentException or
                    InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or
                    System.ComponentModel.Win32Exception or OperationCanceledException)
                {
                    if (previousStatus != error.GetType().Name)
                    {
                        logger.LogWarning("Agent update handoff unavailable: {ErrorType}.", error.GetType().Name);
                        previousStatus = error.GetType().Name;
                    }
                }
            }
            double seconds = settings.Current.SettingsPollSeconds * (0.8 + Random.Shared.NextDouble() * 0.4);
            try
            {
                if (notifications is null) await Task.Delay(TimeSpan.FromSeconds(seconds), clock, stoppingToken);
                else await notifications.WaitForUpdateAsync(TimeSpan.FromSeconds(seconds), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
