using Vigiloom.Contracts.Agent;

namespace Vigiloom.Operations.Domain.Logs;

/// <summary>A host log record committed for an authenticated Agent.</summary>
public sealed class HostLog
{
    private HostLog() { }

    public HostLog(Guid agentId, AgentLogBatch batch, int ordinal, DateTimeOffset receivedAt)
    {
        AgentLogRecord item = batch.Items[ordinal];
        AgentId = agentId; BatchId = batch.BatchId; Ordinal = ordinal; MessageId = item.MessageId;
        SourceId = batch.SourceId; SourceKind = batch.SourceKind; SourceName = batch.SourceName;
        ParserVersion = batch.ParserVersion; OccurredAt = item.OccurredAt; ReceivedAt = receivedAt.ToUniversalTime();
        Content = item.Content; Provider = item.Provider; EventId = item.EventId; Level = item.Level;
        User = item.User; Process = item.Process; GapReason = item.Gap?.Reason; GapAffectedCount = item.Gap?.AffectedCount;
        Describe();
    }

    public long RowId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid BatchId { get; private set; }
    public int Ordinal { get; private set; }
    public Guid MessageId { get; private set; }
    public Guid SourceId { get; private set; }
    public AgentLogSourceKind SourceKind { get; private set; }
    public string SourceName { get; private set; } = "";
    public int ParserVersion { get; private set; }
    public DateTimeOffset? OccurredAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public string Content { get; private set; } = "";
    public long? LayoutId { get; private set; }
    public EventLayout? Layout { get; private set; }
    public string? EventValues { get; private set; }

    internal void Pack(EventLayout layout, string values)
    {
        Layout = layout;
        EventValues = values;
        Content = "";
    }

    // A serialized journal escapes control characters even inside binary field values.
    internal const string Utf8Field = "{\"Encoding\":\"utf8\",\"Value\":\"";
    internal const string BinaryField = "{\"Encoding\":\"base64\",\"Value\":\"";

    internal void PackLinux()
    {
        if (GapReason.HasValue || Content.Length == 0) return;
        string compact = Content;
        if (SourceKind == AgentLogSourceKind.Journal)
        {
            if (compact.AsSpan().ContainsAny('\u001e', '\u001f')) return;
            compact = compact.Replace(Utf8Field, "\u001f", StringComparison.Ordinal)
                .Replace(BinaryField, "\u001e", StringComparison.Ordinal);
        }
        if (System.Text.Encoding.UTF8.GetByteCount(compact) >= Content.Length * 2) return;
        EventValues = compact;
        Content = "";
    }

    internal string OriginalContent => Restore(SourceKind, Content, Layout?.Pattern, EventValues);

    internal static string Restore(AgentLogSourceKind kind, string content, string? pattern, string? values) =>
        values is null ? content : kind switch
        {
            AgentLogSourceKind.Journal => values.Replace("\u001f", Utf8Field, StringComparison.Ordinal)
                .Replace("\u001e", BinaryField, StringComparison.Ordinal),
            AgentLogSourceKind.TextFile => values,
            _ => WindowsEventLayout.Expand(pattern ?? throw new InvalidDataException("Missing log layout."), values)
        };
    public string? Provider { get; private set; }
    public long? EventId { get; private set; }
    public string? Level { get; private set; }
    public string? User { get; private set; }
    public string? Process { get; private set; }
    public AgentLogGapReason? GapReason { get; private set; }
    public long? GapAffectedCount { get; private set; }

    public string? Channel { get; private set; }
    public string? EventUser { get; private set; }
    public string? EventProcess { get; private set; }
    public string? Summary { get; private set; }

    internal void Describe()
    {
        LogDescription description = LogDescription.Read(SourceKind, OriginalContent, Provider, EventId);
        Channel = description.Channel;
        EventUser = description.User;
        EventProcess = description.Process;
        Summary = description.Summary;
    }

    public bool Matches(AgentLogBatch batch, AgentLogRecord item) => SourceId == batch.SourceId &&
        SourceKind == batch.SourceKind && string.Equals(SourceName, batch.SourceName, StringComparison.Ordinal) &&
        ParserVersion == batch.ParserVersion && OccurredAt == item.OccurredAt &&
        string.Equals(OriginalContent, item.Content, StringComparison.Ordinal) && string.Equals(Provider, item.Provider, StringComparison.Ordinal) &&
        EventId == item.EventId && string.Equals(Level, item.Level, StringComparison.Ordinal) &&
        string.Equals(User, item.User, StringComparison.Ordinal) && string.Equals(Process, item.Process, StringComparison.Ordinal) &&
        GapReason == item.Gap?.Reason && GapAffectedCount == item.Gap?.AffectedCount;
}
