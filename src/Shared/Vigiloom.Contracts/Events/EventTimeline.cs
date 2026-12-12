namespace Vigiloom.Contracts.Events;

/// <summary>A reference to an existing event or detection; original evidence remains with its source.</summary>
public sealed record EventTimelineEntry(string Source, DateTimeOffset Time, Guid ResourceId, string ResourceKind,
    string Summary, string Evidence, string Link, string? RuleLink = null);

public sealed record EventTimelinePage(IReadOnlyList<EventTimelineEntry> Items, int Page, bool HasMore, bool LimitReached);

public sealed record EventTimelineQuery(DateTimeOffset From, DateTimeOffset Until, Guid? GroupId = null, string? Source = null, int Page = 1)
{
    public bool ExcludeSelf { get; init; }
    public bool? Recovered { get; init; }
    public bool SecurityOnly { get; init; }
    public Guid? ResourceId { get; init; }
    public string? Search { get; init; }
}

/// <summary>One stable event summary delivered to the Operations timeline.</summary>
public sealed record EventTimelineDelivery(Guid MessageId, EventTimelineEntry Entry)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? TraceId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? InstanceId { get; init; }
}

public static class TraceTimelineSummary
{
    public const string Failed = "應用程式追蹤失敗";
    public const string Slow = "應用程式請求延遲";
}

/// <summary>Temporal work type for a timeline summary.</summary>
public static class EventTimelineWork
{
    public const string Kind = "event-timeline.append.v1";
    public const string BatchKind = "event-timeline.append-batch.v1";
}

/// <summary>A batch of timeline summaries delivered together.</summary>
public sealed record EventTimelineBatch(EventTimelineDelivery[] Items);
