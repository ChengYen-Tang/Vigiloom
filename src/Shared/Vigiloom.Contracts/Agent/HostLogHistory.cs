namespace Vigiloom.Contracts.Agent;

/// <summary>A host log or recorded collection gap. A missing source time remains unknown.</summary>
public sealed record HostLogEntry(Guid AgentId, Guid MessageId, Guid SourceId, AgentLogSourceKind SourceKind,
    string SourceName, int ParserVersion, DateTimeOffset? OccurredAt, DateTimeOffset ReceivedAt,
    string Content, string? Provider, long? EventId, string? Level, string? User, string? Process,
    AgentLogGap? Gap, string? Channel = null, string? EventUser = null, string? EventProcess = null, string? Summary = null);

/// <summary>A bounded receipt-time page; the continuation token is opaque to clients.</summary>
public sealed record HostLogPage(IReadOnlyList<HostLogEntry> Items, string? NextCursor, int RetentionDays = 14);
public sealed record HostLogFilter(AgentLogSourceKind? SourceKind, string? Level, string? Search,
    string? Channel = null, string? Provider = null, long? EventId = null, string? User = null, string? Process = null)
{
    public bool IsValid() => (SourceKind is null || Enum.IsDefined(SourceKind.Value)) &&
        Level?.Length is not > 64 && Search?.Length is not > 200 && Channel?.Length is not > 512 &&
        Provider?.Length is not > 256 && EventId is not < 0 && User?.Length is not > 256 && Process?.Length is not > 512;
}
public sealed record HostLogEvidenceView(string SourceName, int ParserVersion, DateTimeOffset ReceivedAt, string Content,
    string? Summary = null, IReadOnlyList<HostLogField>? Fields = null);
public sealed record HostLogField(string Name, string Value);

