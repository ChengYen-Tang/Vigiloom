using Vigiloom.BuildingBlocks.Identifiers;

namespace Vigiloom.Operations.Domain;

/// <summary>A LINE request and its stable retry key; acceptance does not mean a user read it.</summary>
public sealed class LineDelivery
{
    public Guid Id { get; set; } = ResourceIds.Create();
    public long RowId { get; private set; }
    public Guid? NotificationId { get; set; }
    public Guid GroupId { get; set; }
    public required string Recipient { get; set; }
    public required string Text { get; set; }
    // After partial deletion an attempted delivery keeps its original retry payload.
    // Track its remaining notifications until the last owner is removed.
    public string? RemainingNotificationIds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? FirstAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FailureCode { get; set; }
}
