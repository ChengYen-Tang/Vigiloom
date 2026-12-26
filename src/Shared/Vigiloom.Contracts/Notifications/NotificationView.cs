namespace Vigiloom.Contracts.Notifications;

/// <summary>A generated notification request. Delivery is tracked separately by its channel.</summary>
public sealed record NotificationView(Guid Id, Guid MessageId, string Source, DateTimeOffset OccurredAt, string Title, string Detail,
    Guid? ResourceId, Guid? EvidenceOwnerId, Guid? EvidenceId, Guid? RuleTestId);

public sealed record NotificationPage(IReadOnlyList<NotificationView> Items, int Page, bool HasMore, int RetentionDays = 365);
public sealed record NotificationQuery(int Page, string? Source = null, DateOnly? Start = null, DateOnly? End = null);

/// <summary>An alert episode. For service health, state -1 means the instance was removed and RecoveredAt is its closure time, not a recovery.</summary>
public sealed record AlertEpisode(Guid Id, string Source, Guid ResourceId, string? Target, Guid? CheckId,
    DateTimeOffset OpenedAt, DateTimeOffset? RecoveredAt, int? State);
public sealed record AlertEpisodePage(IReadOnlyList<AlertEpisode> Items, int Page, bool HasMore);
public readonly record struct AlertTrendPoint(Guid ResourceId, bool IsDevice, DateTimeOffset OpenedAt);

public interface INotificationReader
{
    Task<NotificationPage> GetRecentAsync(NotificationQuery query, CancellationToken token);
    Task<AlertEpisodePage> GetEpisodesAsync(NotificationQuery query, CancellationToken token);
}
