using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Retention;

/// <summary>Applies the application metric policy using the existing five-minute rollups.</summary>
internal sealed class MetricRetentionCleanup(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int PageSize = 100;

    internal async Task<(long Pruned, long Expired)> RunAsync(CancellationToken token)
    {
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        await using ServiceObservabilityDbContext query = await contexts.CreateDbContextAsync(token);
        Domain.Telemetry.TelemetryRetentionSetting? policy = await query.TelemetryRetentionSettings.AsNoTracking().SingleAsync(x => x.Slot == 1, token);
        DateTimeOffset now = await query.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset cutoff = now.AddDays(-policy.MetricRawDays).AddMinutes(-5);
        DateTimeOffset summaryCutoff = now.AddDays(-policy.MetricRollupDays).AddMinutes(-5);
        DateTimeOffset cursorStart = DateTimeOffset.UnixEpoch;
        long cursorRow = 0, pruned = 0, expired = 0;
        while (true)
        {
            var windows = await query.MetricRollupWindows.AsNoTracking()
                .Where(x => ((!x.RawPruned && x.WindowStart <= cutoff) || x.WindowStart <= summaryCutoff ||
                    query.Services.Any(service => service.Id == x.ServiceId && service.MetricRetainedAfter >= x.WindowStart.AddMinutes(5))) &&
                    (x.WindowStart > cursorStart || x.WindowStart == cursorStart && x.RowId > cursorRow))
                .OrderBy(x => x.WindowStart).ThenBy(x => x.RowId)
                .Select(x => new { x.RowId, x.ServiceId, x.WindowStart }).Take(PageSize).ToArrayAsync(token);
            if (windows.Length == 0) break;
            foreach (var window in windows)
            {
                int result;
                do { result = await ProcessAsync(window.ServiceId, window.RowId, token); } while (result == 3);
                if (result == 1) pruned++;
                if (result == 2) expired++;
            }
            cursorStart = windows[^1].WindowStart;
            cursorRow = windows[^1].RowId;
        }
        while (true)
        {
            IQueryable<long> ids = query.MetricContexts.Where(x => !query.MetricPoints.Any(point => point.ContextId == x.RowId && point.ServiceId == x.ServiceId))
                .OrderBy(x => x.RowId).Select(x => x.RowId).Take(500);
            if (await query.MetricContexts.Where(x => ids.Contains(x.RowId)).ExecuteDeleteAsync(token) < 500) break;
        }
        return (pruned, expired);
    }

    internal async Task<int> ProcessAsync(Guid serviceId, long rowId, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Domain.Telemetry.TelemetryRetentionSetting? policy = await db.TelemetryRetentionSettings.FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
        if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), serviceId, token)) return 0;
        Domain.Telemetry.MetricRollupWindow? state = await db.MetricRollupWindows.SingleOrDefaultAsync(x => x.RowId == rowId && x.ServiceId == serviceId, token);
        if (state is null) return 0;
        Domain.MonitoredService? service = await db.Services.SingleAsync(x => x.Id == serviceId, token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset end = state.WindowStart.AddMinutes(5);
        bool expiring = service.MetricRetainedAfter >= end;
        if (!expiring && end > now.AddDays(-policy.MetricRawDays)) return 0;

        if (expiring || end <= now.AddDays(-policy.MetricRollupDays))
        {
            // Advance the rejection boundary in time order so existing older windows remain readable.
            if (await db.MetricRollupWindows.AnyAsync(x => x.ServiceId == serviceId && x.WindowStart < state.WindowStart, token)) return 0;
            (bool safe, bool finished) = await MetricWindowPruning.RemoveExpiredBatchAsync(db, state, token);
            if (!safe) return 0;
            if (service.MetricRetainedAfter is null || service.MetricRetainedAfter < end) service.MetricRetainedAfter = end;
            if (!finished)
            {
                // Invalidate readers which captured this window before the first batch committed.
                db.Entry(state).Property(x => x.InputRevision).IsModified = true;
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return 3;
            }
            await db.MetricRollupSeries.Where(x => x.WindowRowId == state.RowId).ExecuteDeleteAsync(token);
            db.MetricRollupWindows.Remove(state);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return 2;
        }

        if (!await MetricWindowPruning.PruneAsync(db, state, token)) return 0;
        await transaction.CommitAsync(token);
        return 1;
    }
}
