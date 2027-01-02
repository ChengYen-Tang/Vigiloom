using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application;

public sealed class NotificationReader(IDbContextFactory<OperationsDbContext> contexts) : INotificationReader
{
    public async Task<MonitoringChange[]> GetPingChangesAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        return await (from entry in db.PingAlertEvents.AsNoTracking()
                      join alert in db.PingAlerts on entry.AlertId equals alert.Id
                      where query.Ids.Contains(alert.DeviceId) && entry.OccurredAt >= query.From && entry.OccurredAt < query.Until
                      orderby entry.OccurredAt descending, entry.RowId descending
                      select new MonitoringChange(alert.DeviceId, entry.OccurredAt,
                          entry.IsRecovery ? MonitoringChangeKind.PingRecovered : MonitoringChangeKind.PingOffline, alert.Target, ""))
            .Take(3).ToArrayAsync(token);
    }

    public async Task<AlertTrendPoint[]> GetTrendAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        // Keep the episode reader's ordering and maximum (1,000 pages of 50).
        return await db.PingAlerts.Where(x => x.OpenedAt >= start && x.OpenedAt < end)
            .Select(x => new { ResourceId = x.DeviceId, IsDevice = true, x.OpenedAt, x.RowId })
            .Concat(db.ServiceHealthAlerts.Where(x => x.OpenedAt >= start && x.OpenedAt < end)
                .Select(x => new { ResourceId = x.ServiceId, IsDevice = false, x.OpenedAt, x.RowId }))
            .OrderByDescending(x => x.OpenedAt).ThenByDescending(x => x.RowId).ThenByDescending(x => x.IsDevice)
            .Take(50_000)
            .Select(x => new AlertTrendPoint(x.ResourceId, x.IsDevice, x.OpenedAt))
            .ToArrayAsync(token);
    }

    public async Task<AlertEpisodePage> GetEpisodesAsync(NotificationQuery query, CancellationToken token)
    {
        if (query.Page is < 1 or > 1000 || query.Source is { Length: > 64 } || query.Start > query.End)
            throw new ArgumentOutOfRangeException(nameof(query));
        const int pageSize = 50;
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        var ping = db.PingAlerts.AsNoTracking().Where(x => query.Source == null || query.Source == "" || query.Source == "ping")
            .Select(x => new { x.Id, Source = "ping", ResourceId = x.DeviceId, Target = (string?)x.Target,
                CheckId = (Guid?)null, x.OpenedAt, x.RecoveredAt, State = (int?)null, x.RowId });
        var service = db.ServiceHealthAlerts.AsNoTracking().Where(x => query.Source == null || query.Source == "" || query.Source == "service-health")
            .Select(x => new { x.Id, Source = "service-health", ResourceId = x.ServiceId, Target = (string?)null,
                CheckId = (Guid?)x.TargetId, x.OpenedAt, x.RecoveredAt, State = (int?)x.State, x.RowId });
        var episodes = ping.Concat(service);
        if (query.Start is { } start)
            episodes = episodes.Where(x => x.OpenedAt >= new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        if (query.End is { } end && end != DateOnly.MaxValue)
            episodes = episodes.Where(x => x.OpenedAt < new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        var rows = await episodes.OrderByDescending(x => x.OpenedAt).ThenByDescending(x => x.RowId).ThenBy(x => x.Source)
            .Skip((query.Page - 1) * pageSize).Take(pageSize + 1).ToArrayAsync(token);
        return new(rows.Take(pageSize).Select(x => new AlertEpisode(x.Id, x.Source, x.ResourceId, x.Target, x.CheckId,
            x.OpenedAt, x.RecoveredAt, x.State)).ToArray(), query.Page, rows.Length > pageSize && query.Page < 1000);
    }

    public async Task<NotificationPage> GetRecentAsync(NotificationQuery query, CancellationToken token)
    {
        if (query.Page is < 1 or > 1000 || query.Source is { Length: > 64 } || query.Start > query.End)
            throw new ArgumentOutOfRangeException(nameof(query));
        const int pageSize = 50;
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Domain.Notification>? selected = db.Notifications.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Source)) selected = selected.Where(x => x.Source == query.Source);
        if (query.Start is { } start)
        {
            DateTimeOffset from = new(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            selected = selected.Where(x => x.OccurredAt >= from);
        }
        if (query.End is { } end && end != DateOnly.MaxValue)
        {
            DateTimeOffset until = new(end.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            selected = selected.Where(x => x.OccurredAt < until);
        }
        NotificationView[] rows = await selected.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId)
            .Skip((query.Page - 1) * pageSize).Take(pageSize + 1)
            .Select(x => new NotificationView(x.Id, x.MessageId, x.Source, x.OccurredAt, x.Title, x.Detail,
                x.ResourceId, x.EvidenceOwnerId, x.EvidenceId, x.RuleTestId)).ToArrayAsync(token);
        int retentionDays = await db.AuditRetentionSettings.AsNoTracking().Select(x => (int?)x.Days).SingleOrDefaultAsync(token) ?? 365;
        return new(rows.Take(pageSize).ToArray(), query.Page, rows.Length > pageSize && query.Page < 1000, retentionDays);
    }
}
