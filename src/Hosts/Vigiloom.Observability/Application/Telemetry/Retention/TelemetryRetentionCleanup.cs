using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Retention;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Retention;

/// <summary>Removes expired spans and their unreferenced contexts.</summary>
public sealed class TelemetryRetentionCleanup(IDbContextFactory<ServiceObservabilityDbContext> contexts, IHostLogRetention? hostLogs = null, ISecurityDetectionRetention? securityDetections = null)
{
    private const int BatchSize = 500;

    public Task<(long Pruned, long Expired)> RunMetricsAsync(CancellationToken token) => new MetricRetentionCleanup(contexts).RunAsync(token);

    public async Task<long> RunHostLogsAsync(CancellationToken token)
    {
        if (hostLogs is null) throw new InvalidOperationException("Host log retention is not registered.");
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        long total = 0;
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            int removed = securityDetections is null ? 0 : await securityDetections.DeleteBatchAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), now, policy.LogDays, BatchSize, token);
            await tx.CommitAsync(token);
            // Host-log cleanup reads Outbox; use a separate transaction from the security source lock.
            if (removed < BatchSize)
            {
                await using ServiceObservabilityDbContext hostDb = await contexts.CreateDbContextAsync(token);
                await using IDbContextTransaction hostTx = await hostDb.Database.BeginTransactionAsync(token);
                Domain.Telemetry.TelemetryRetentionSetting hostPolicy = await hostDb.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
                DateTimeOffset hostNow = await hostDb.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                removed += await hostLogs.DeleteBatchAsync(hostDb.Database.GetDbConnection(), hostTx.GetDbTransaction(), hostNow, hostPolicy.LogDays, BatchSize - removed, token);
                await hostTx.CommitAsync(token);
            }
            total += removed;
            if (removed < BatchSize) return total;
        }
    }

    public async Task<(long Observations, long Intervals)> RunHealthAsync(CancellationToken token)
    {
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        long observations = 0, intervals = 0;
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting? policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            DateTimeOffset cutoff = now.AddDays(-policy.HealthDays);
            IQueryable<long> observationIds = db.HealthObservations.Where(x => x.ObservedAt < cutoff &&
                    !db.HealthSchedules.Any(schedule => schedule.TargetId == x.TargetId && schedule.LastEvaluatedAt == x.ObservedAt))
                .OrderBy(x => x.ObservedAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            IQueryable<long> intervalIds = db.HealthStateIntervals.Where(x => x.EndedAt != null && x.EndedAt < cutoff)
                .OrderBy(x => x.EndedAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            int removedObservations = await db.HealthObservations.Where(x => observationIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            int removedIntervals = await db.HealthStateIntervals.Where(x => intervalIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            if (removedIntervals > 0)
            {
                // The existing history reader uses this version to detect concurrent cleanup.
                db.Entry(policy).Property(x => x.HealthDays).IsModified = true;
                await db.SaveChangesAsync(token);
            }
            await tx.CommitAsync(token);
            observations += removedObservations; intervals += removedIntervals;
            if (removedObservations < BatchSize && removedIntervals < BatchSize) return (observations, intervals);
        }
    }

    public async Task<(long Logs, long Spans)> RunAsync(CancellationToken token)
    {
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        long spans = 0;
        while (true)
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
            Domain.Telemetry.TelemetryRetentionSetting? policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            DateTimeOffset traceCutoff = now.AddDays(-policy.TraceDays);
            IQueryable<long> traceIds = db.TraceSpans.Where(x => x.StartedAt < traceCutoff).OrderBy(x => x.StartedAt).ThenBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            int removedSpans = await db.TraceSpans.Where(x => traceIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            IQueryable<long> traceContextIds = db.TraceContexts.Where(c => !db.TraceSpans.Any(x => x.ContextId == c.RowId && x.ServiceId == c.ServiceId))
                .OrderBy(x => x.RowId).Select(x => x.RowId).Take(BatchSize);
            int removedTraceContexts = await db.TraceContexts.Where(x => traceContextIds.Contains(x.RowId)).ExecuteDeleteAsync(token);
            await tx.CommitAsync(token);
            spans += removedSpans;
            if (removedSpans < BatchSize && removedTraceContexts < BatchSize)
                return (0, spans);
        }
    }

}
