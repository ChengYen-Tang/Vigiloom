using System.Text.Json.Serialization;

namespace Vigiloom.Infrastructure.Clients.Platform;

public sealed record LineGroupView(Guid Id, string ExternalId, string? Name, bool Approved, DateTimeOffset LastSeenAt);
public sealed record LineChannelView(bool Enabled, bool HasAccessToken, bool HasChannelSecret, IReadOnlyList<LineGroupView> Groups, int AggregationSeconds = 10);
public sealed record LineChannelUpdate([property: JsonRequired] bool Enabled, string? AccessToken, string? ChannelSecret, int? AggregationSeconds = null);
public sealed record LineDeliveryView(Guid Id, string Status, string? FailureCode, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
public sealed record LineDeliverySummary(Guid Id, string GroupName, string Status, string? FailureCode, DateTimeOffset CreatedAt, bool? IsTest,
    DateTimeOffset? FirstAttemptAt = null, DateTimeOffset? CompletedAt = null, string? Message = null);
