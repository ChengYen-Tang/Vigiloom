namespace Vigiloom.Contracts.Agent;

/// <summary>A host log or recorded collection gap. A missing source time remains unknown.</summary>
public sealed record HostLogEntry(Guid AgentId, Guid MessageId, Guid SourceId, AgentLogSourceKind SourceKind,
    string SourceName, int ParserVersion, DateTimeOffset? OccurredAt, DateTimeOffset ReceivedAt,
    string Content, string? Provider, long? EventId, string? Level, string? User, string? Process,
    AgentLogGap? Gap, string? Channel = null, string? EventUser = null, string? EventProcess = null, string? Summary = null);

/// <summary>A bounded receipt-time page; the continuation token is opaque to clients.</summary>
public sealed record HostLogPage(IReadOnlyList<HostLogEntry> Items, string? NextCursor, int RetentionDays = 14,
    HostLogFacets? Facets = null)
{
    public const int PageSize = 25;
}

public sealed record HostLogFacets(IReadOnlyList<LogCategory> Categories, IReadOnlyList<LogCount> Levels,
    IReadOnlyList<string> Providers);
public sealed record LogCategory(AgentLogSourceKind Kind, string? Channel, Guid? FileId, string? FileName, long Count);
public sealed record LogCount(string? Level, long Count);

public sealed record HostLogFilter(AgentLogSourceKind? SourceKind, string? Level, string? Search,
    string? Channel = null, string? Provider = null, long? EventId = null, string? User = null, string? Process = null, bool Exact = false, Guid? FileId = null, bool IncludeFacets = false, int Page = 1)
{
    public bool IsValid() => Page is >= 1 and <= int.MaxValue / HostLogPage.PageSize &&
        FileId is not { Version: not 7 } && (SourceKind is null || Enum.IsDefined(SourceKind.Value)) &&
        Level?.Length is not > 64 && Search?.Length is not > 200 && Channel?.Length is not > 512 &&
        Provider?.Length is not > 256 && EventId is not < 0 && User?.Length is not > 256 && Process?.Length is not > 512;
}
public sealed record HostLogEvidenceView(string SourceName, int ParserVersion, DateTimeOffset ReceivedAt, string Content,
    string? Summary = null, IReadOnlyList<HostLogField>? Fields = null);
public sealed record HostLogField(string Name, string Value);
