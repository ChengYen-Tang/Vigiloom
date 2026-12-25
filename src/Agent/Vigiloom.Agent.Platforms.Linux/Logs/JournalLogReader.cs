using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Logs;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Platforms.Linux.Logs;

[SupportedOSPlatform("linux")]
public sealed class JournalLogReader : INativeLogSourceReader
{
    public string InitialCursor(CancellationToken token)
    {
        try { return NativeLogCursor.Encode(JournalSource.Tail(token)); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("System journal support is unavailable.", exception); }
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
            foreach (JournalReadResult result in JournalSource.ReadFrom(NativeLogCursor.Decode(cursor), token))
                if (!accept(ConvertResult(result))) break;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("System journal support is unavailable.", exception); }
    }

    private static LogReadResult ConvertResult(JournalReadResult result) =>
        result.Status switch
        {
            JournalReadStatus.End => new LogReadResult(LogReadStatus.End),
            JournalReadStatus.CursorMissing => new LogReadResult(LogReadStatus.Gap, NativeLogCursor.Restart,
                Gap: new(AgentLogGapReason.CursorLost, null)),
            JournalReadStatus.Oversized => new LogReadResult(LogReadStatus.Gap, NativeLogCursor.Encode(result.NextCursor!),
                Gap: new(AgentLogGapReason.Oversized, 1)),
            JournalReadStatus.Record when result.Observation is not null => new LogReadResult(LogReadStatus.Record,
                NativeLogCursor.Encode(result.NextCursor!), new(result.Observation.OccurredAt, result.Observation.Content,
                    result.Observation.Provider, null, result.Observation.Level, result.Observation.User, result.Observation.Process)),
            _ => throw new InvalidDataException("Invalid journal observation.")
        };
}
