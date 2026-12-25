using System.Runtime.Versioning;
using System.ComponentModel;
using Vigiloom.Agent.Core.Logs;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Platforms.Windows.Logs;

[SupportedOSPlatform("windows")]
public sealed class WindowsEventLogReader(string channel) : INativeLogSourceReader
{
    public string? InitialCursor(CancellationToken token)
    {
        try { return EventLogSource.Tail(channel, token) is { } bookmark ? NativeLogCursor.Encode(bookmark) : NativeLogCursor.Restart; }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 5) { throw new UnauthorizedAccessException("Windows event source access was denied.", exception); }
    }

    public ValueTask<LogReadResult> ReadAsync(string? cursor, CancellationToken token)
    {
        LogReadResult? result = null;
        ReadBatch(cursor, item => { result = item; return false; }, token);
        return ValueTask.FromResult(result!);
    }

    public void ReadBatch(string? cursor, Func<LogReadResult, bool> accept, CancellationToken token)
    {
        try
        {
            foreach (EventLogReadResult result in EventLogSource.ReadFrom(channel, NativeLogCursor.Decode(cursor), AgentLogBatchCodec.MaximumContentCharacters, token))
                if (!accept(ConvertResult(result))) break;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 5) { throw new UnauthorizedAccessException("Windows event source access was denied.", exception); }
        catch (Win32Exception exception) { throw new IOException("Windows event source is unavailable.", exception); }
    }

    private static LogReadResult ConvertResult(EventLogReadResult result) =>
        result.Status switch
        {
            EventLogReadStatus.End => new LogReadResult(LogReadStatus.End),
            EventLogReadStatus.CursorMissing => new LogReadResult(LogReadStatus.Gap, NativeLogCursor.Restart,
                Gap: new(AgentLogGapReason.CursorLost, null)),
            EventLogReadStatus.Oversized => new LogReadResult(LogReadStatus.Gap, NativeLogCursor.Encode(result.NextCursor!),
                Gap: new(AgentLogGapReason.Oversized, 1)),
            EventLogReadStatus.Record when result.Observation is { } item => new LogReadResult(LogReadStatus.Record,
                NativeLogCursor.Encode(result.NextCursor!), new(item.OccurredAt, item.Xml, item.Provider, item.EventId,
                    item.Level, item.User, item.Process)),
            _ => throw new InvalidDataException("Invalid Windows event observation.")
        };
}
