using Microsoft.EntityFrameworkCore;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Retention;

/// <summary>Preserves open alerts and notifications not yet queued for an enabled channel.</summary>
internal static class AlertRetention
{
    internal static async Task<(long Episodes, long Notifications)> CountAsync(OperationsDbContext db, DateTimeOffset cutoff, CancellationToken token)
    {
        long ping = await db.PingAlerts.LongCountAsync(x => x.RecoveredAt != null && x.RecoveredAt < cutoff, token);
        long service = await db.ServiceHealthAlerts.LongCountAsync(x => x.RecoveredAt != null && x.RecoveredAt < cutoff, token);
        long notifications = await db.Notifications.LongCountAsync(notification => notification.OccurredAt < cutoff &&
            !db.LineSettings.Any(settings => settings.Slot == 1 && settings.Enabled && settings.LastNotificationRowId < notification.RowId), token);
        return (ping + service, notifications);
    }

    internal static async Task<int> DeleteBatchAsync(OperationsDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        IQueryable<Guid> ping = db.PingAlerts.Where(x => x.RecoveredAt != null && x.RecoveredAt < cutoff)
            .OrderBy(x => x.RecoveredAt).ThenBy(x => x.RowId).Select(x => x.Id).Take(batchSize);
        int removed = await db.PingAlerts.Where(x => ping.Contains(x.Id)).ExecuteDeleteAsync(token);
        if (removed < batchSize)
        {
            IQueryable<Guid> service = db.ServiceHealthAlerts.Where(x => x.RecoveredAt != null && x.RecoveredAt < cutoff)
                .OrderBy(x => x.RecoveredAt).ThenBy(x => x.RowId).Select(x => x.Id).Take(batchSize - removed);
            removed += await db.ServiceHealthAlerts.Where(x => service.Contains(x.Id)).ExecuteDeleteAsync(token);
        }
        if (removed < batchSize)
        {
            long? cursor = await LockPendingCursorAsync(db, token);
            IQueryable<Guid> notifications = EligibleNotifications(db, cutoff, cursor).OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId)
                .Select(x => x.Id).Take(batchSize - removed);
            removed += await db.Notifications.Where(x => notifications.Contains(x.Id)).ExecuteDeleteAsync(token);
        }
        return removed;
    }

    private static IQueryable<Domain.Notification> EligibleNotifications(OperationsDbContext db, DateTimeOffset cutoff, long? cursor) =>
        db.Notifications.Where(x => x.OccurredAt < cutoff && (cursor == null || x.RowId <= cursor));

    // LINE changes its cursor under the same row lock before queuing notifications.
    private static Task<long?> LockPendingCursorAsync(OperationsDbContext db, CancellationToken token) =>
        db.Database.SqlQueryRaw<long?>("""
            SELECT CASE WHEN [Enabled] = 1 THEN [LastNotificationRowId] END AS [Value]
            FROM [operations].[LineSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1
            """).SingleOrDefaultAsync(token);
}
