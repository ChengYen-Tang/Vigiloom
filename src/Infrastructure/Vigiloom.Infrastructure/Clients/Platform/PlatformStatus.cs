using Microsoft.Extensions.Logging;
using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Platform;

public enum ObservationState { Unknown, Healthy, Unhealthy }
public sealed record SchedulerObservation(ObservationState State, DateTimeOffset? LastHeartbeat, int Current, int Stale, int Unknown, bool Available);
public sealed record PlatformStatusSnapshot(
    DateTimeOffset ObservedAt, ObservationState Database, SchedulerObservation Scheduler,
    WorkerDiagnosticsInfo? Workers, DateTimeOffset? LastAgentBatch, bool AgentQueryAvailable,
    IReadOnlyList<SourceReceptionSummary>? TelemetrySources);

/// <summary>Combines independent, non-secret observations without equating liveness and health.</summary>
public sealed class PlatformStatus(
    RemoteJobOverview operations, IAgentReceiverMonitoring receiver, ReceptionManagement telemetry, TimeProvider clock, ILogger<PlatformStatus> logger)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SchedulerStaleAfter = TimeSpan.FromMinutes(1);
    // Hangfire stores SQL datetime, which rounds to roughly 3 ms and can round ahead.
    private static readonly TimeSpan SqlDatetimeRoundingTolerance = TimeSpan.FromMilliseconds(4);

    public async Task<PlatformStatusSnapshot> GetAsync(CancellationToken token)
    {
        DateTimeOffset now = clock.GetUtcNow();
        ObservationState database = ObservationState.Unknown;
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            database = await operations.DatabaseHealthyAsync(timeout.Token) ? ObservationState.Healthy : ObservationState.Unhealthy;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) { logger.LogWarning("Database health unavailable: {ExceptionType}", exception.GetType().Name); }

        SchedulerObservation scheduler = new(ObservationState.Unknown, null, 0, 0, 0, false);
        WorkerDiagnosticsInfo? snapshots = null;
        DateTimeOffset? lastBatch = null;
        bool receiverAvailable = false;
        IReadOnlyList<SourceReceptionSummary>? telemetrySources = null;
        if (database == ObservationState.Healthy)
        {
            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                SchedulerHeartbeatsInfo reading = await operations.SchedulerAsync(timeout.Token);
                now = reading.ObservedAt;
                int current = reading.Values.Count(value => value is { } heartbeat && heartbeat <= now + SqlDatetimeRoundingTolerance && now - heartbeat <= SchedulerStaleAfter);
                int stale = reading.Values.Count(value => value is { } heartbeat && heartbeat <= now && now - heartbeat > SchedulerStaleAfter);
                int unknown = reading.Values.Count - current - stale;
                DateTimeOffset? latest = reading.Values.Where(value => value is not null).Max();
                ObservationState state = reading.Values.Count == 0 || unknown > 0 ? ObservationState.Unknown
                    : stale > 0 ? ObservationState.Unhealthy : ObservationState.Healthy;
                scheduler = new(state, latest, current, stale, unknown, true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { logger.LogWarning("Scheduler health unavailable: {ExceptionType}", exception.GetType().Name); }

            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                snapshots = await operations.WorkersAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { logger.LogWarning("Worker diagnostics unavailable: {ExceptionType}", exception.GetType().Name); }

            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                lastBatch = await receiver.LastCommittedBatchAsync(timeout.Token);
                receiverAvailable = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { logger.LogWarning("Agent receiver observation unavailable: {ExceptionType}", exception.GetType().Name); }

            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                telemetrySources = await telemetry.ListAsync(1, timeout.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { logger.LogWarning("Application telemetry observation unavailable: {ExceptionType}", exception.GetType().Name); }
        }
        return new(now, database, scheduler, snapshots, lastBatch, receiverAvailable, telemetrySources);
    }
}
