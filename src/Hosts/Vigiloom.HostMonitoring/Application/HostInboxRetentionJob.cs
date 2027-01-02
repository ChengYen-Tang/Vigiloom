using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.HostMonitoring.Application;

public sealed class HostInboxRetentionJob(HostInboxCleanup cleanup, HostLogIdentityCleanup identities, HostWorkRetention work,
    ILogger<HostInboxRetentionJob> logger, IHttpClientFactory clients, TimeProvider clock,
    Diagnostics.DiagnosticVolume diagnostics) : IHostInboxRetentionJob
{
    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(CancellationToken token)
    {
        try { await diagnostics.CleanupAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogError(error, "Diagnostic cleanup failed. Continuing with Host retention.");
        }
        int count = await cleanup.RunAsync(token);
        logger.LogInformation("Removed {Count} expired Agent receipts", count);
        int removedWork = await work.RunAsync(token);
        logger.LogInformation("Removed {Count} completed Host work records", removedWork);
        using HttpClient client = clients.CreateClient("host-log-retention");
        TelemetryRetentionSnapshot settings = await client.GetFromJsonAsync<TelemetryRetentionSnapshot>("internal/v1/telemetry-retention", token)
            ?? throw new InvalidOperationException("Missing log retention settings.");
        int removedIds = await identities.RunAsync(clock.GetUtcNow().AddDays(-settings.LogDays), token);
        logger.LogInformation("Removed {Count} obsolete host Log identities", removedIds);
    }
}
