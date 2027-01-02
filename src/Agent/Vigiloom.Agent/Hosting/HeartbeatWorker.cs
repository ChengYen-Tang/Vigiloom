using Vigiloom.Agent.Hosting.Diagnostics;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Security;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Agent.Hosting.Logs;
using Vigiloom.Agent.Hosting.Inventory;
using Vigiloom.Agent.Hosting.Integrity;
using Vigiloom.Agent.Hosting.Baseline;

namespace Vigiloom.Agent.Hosting;

/// <summary>Runs the initial heartbeat schedule; configuration synchronization will supply its effective interval.</summary>
internal sealed class HeartbeatWorker(AgentHeartbeatClient client, AgentSettingsRuntime settings, AgentQueueCapacityRuntime capacity, AgentMetricSettingsRuntime metrics, AgentLogSettingsRuntime logs, IConfiguration configuration, TimeProvider clock, ILogger<HeartbeatWorker> logger, AgentLogStatusRuntime? logStatus = null, InventorySettingsRuntime? inventory = null, AgentIntegritySettingsRuntime? integrity = null, AgentBaselineSettingsRuntime? baseline = null, AgentModuleFailures? failures = null, AgentHeartbeatConnection? connection = null, AgentDiagnostics? diagnostics = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? previous = null;
        string? verifiedYara = null;
        DateTimeOffset verifyAgain = DateTimeOffset.MinValue;
        using MetricResourceMonitor resources = new();
        AgentSelfMetrics selfMetrics = new(resources, clock);
        using HeartbeatSchedule timer = new(clock, Random.Shared.Next(3001));
        while (!stoppingToken.IsCancellationRequested)
        {
            string status;
            Exception? failure = null;
            AgentRuntimeReport? runtime = null;
            try
            {
                string? directory = configuration["Vigiloom:Agent:StateDirectory"];
                string? server = configuration["Vigiloom:Agent:Server"];
                if (string.IsNullOrWhiteSpace(directory) || !Uri.TryCreate(server, UriKind.Absolute, out Uri? uri))
                {
                    if (connection is not null) await connection.DisconnectAsync(stoppingToken);
                    settings.Bind(null);
                    capacity.Bind(null);
                    metrics.Bind(null);
                    logs.Bind(null);
                    inventory?.Bind(null);
                    integrity?.Bind(null);
                    baseline?.Bind(null);
                    status = "NotConfigured";
                }
                else
                {
                    IdentityVault vault = new(directory);
                    AgentSettingsOwner? owner = await AgentSettingsClient.GetOwnerAsync(vault, uri, stoppingToken);
                    if (!string.Equals(directory, configuration["Vigiloom:Agent:StateDirectory"], StringComparison.Ordinal) ||
                        !string.Equals(server, configuration["Vigiloom:Agent:Server"], StringComparison.Ordinal))
                    {
                        if (connection is not null) await connection.DisconnectAsync(stoppingToken);
                        settings.Bind(null);
                        capacity.Bind(null);
                        metrics.Bind(null);
                        logs.Bind(null);
                        inventory?.Bind(null);
                        integrity?.Bind(null);
                        baseline?.Bind(null);
                        status = "ConfigurationChanged";
                    }
                    else
                    {
                        if (owner is null && connection is not null) await connection.DisconnectAsync(stoppingToken);
                        settings.Bind(owner);
                        capacity.Bind(owner);
                        metrics.Bind(owner);
                        logs.Bind(owner);
                        inventory?.Bind(owner);
                        integrity?.Bind(owner);
                        baseline?.Bind(owner);
                        timer.SetInterval(settings.Current.HeartbeatSeconds);
                        AgentLogStatusObservation? logReport = logStatus?.ForOwner(owner);
                        if (owner is null || logs.ForOwner(owner)?.Revision != logReport?.Report.Revision) logReport = null;
                        runtime = selfMetrics.Read(AgentRuntimeInfo.Report);
                        if (runtime is not null && failures is not null && owner is not null)
                        {
                            AgentFeatures enabled = settings.Current.Features ?? AgentFeatures.All;
                            (AgentFeatures ready, AgentModuleFailure[] errors) = failures.Snapshot(owner);
                            if ((enabled & AgentFeatures.Yara) != 0 && YaraScanWorker.ResolveExecutable(configuration) is { } executable)
                            {
                                DateTimeOffset now = clock.GetUtcNow();
                                if (now >= verifyAgain || executable != verifiedYara)
                                {
                                    verifiedYara = await YaraScanner.ReadVersionAsync(executable, stoppingToken) is not null ? executable : null;
                                    verifyAgain = now.AddMinutes(5);
                                }
                                if (verifiedYara is not null) ready |= AgentFeatures.Yara;
                            }
                            else verifiedYara = null;
                            runtime = runtime with { ModuleFailures = errors, Capabilities = new(enabled, ready & enabled) };
                        }
                        status = (await client.SendAsync(vault, uri, settings.Report(), capacity.Report(), metrics.LossWriterFor(owner), logReport, inventory?.Report(owner), integrity?.Report(owner), baseline?.Report(owner), stoppingToken, runtime, owner)).ToString();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
            {
                failure = ex;
                status = ex.GetType().Name;
            }
            diagnostics?.Heartbeat(status, runtime, failure);
            if (!string.Equals(previous, status, StringComparison.Ordinal))
            {
                if (status == nameof(HeartbeatResult.Accepted)) logger.LogInformation("Agent heartbeat connected.");
                else logger.LogWarning("Agent heartbeat unavailable: {Status}.", status);
                previous = status;
            }
            timer.SetInterval(settings.Current.HeartbeatSeconds);
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
