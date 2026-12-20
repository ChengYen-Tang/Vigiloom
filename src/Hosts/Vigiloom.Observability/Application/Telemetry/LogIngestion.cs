using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Observability.Application.Telemetry;

internal enum LogIngestionStatus { Accepted, Unauthorized, Invalid, BeforeApproval, FutureTimestamp, RetiredInstance, CapacityReached, Busy, RateLimited, BatchTooLarge }
/// <summary>Writes one bounded OTLP resource/scope group within one authorized service transaction.</summary>
internal static class LogIngestion
{
    private const int MaximumRecords = 10_000;
    private const int MaximumContextBytes = 65_536;
    internal const int MaximumRecordBytes = 262_144;
    private const int MaximumGroupBytes = 4 * 1024 * 1024;

    internal static bool ValidGroup(ResourceLogs resource, ScopeLogs scope)
    {
        if (resource.Resource is null || scope.LogRecords.Count is 0 or > MaximumRecords ||
            resource.SchemaUrl.Length > 2048 || scope.SchemaUrl.Length > 2048 ||
            scope.CalculateSize() > MaximumGroupBytes ||
            resource.Resource.CalculateSize() > MaximumContextBytes || (scope.Scope?.CalculateSize() ?? 0) > MaximumContextBytes)
            return false;
        foreach (LogRecord? log in scope.LogRecords)
            if (log.CalculateSize() > MaximumRecordBytes || !ValidId(log.TraceId, 16) || !ValidId(log.SpanId, 8) ||
                !TryEventTime(EffectiveTime(log), out _)) return false;
        return true;
    }

    internal static ApplicationLogItem ToItem(OpenTelemetry.Proto.Logs.V1.LogRecord log, DateTimeOffset received)
    {
        (DateTimeOffset occurred, bool usedReceived, bool usedObserved) = ReadTime(log, received);
        return new(occurred, usedReceived, usedObserved,
            log.TraceId.Length == 0 ? null : log.TraceId.ToByteArray(),
            log.SpanId.Length == 0 ? null : log.SpanId.ToByteArray(), log.ToByteArray());
    }

    internal static (DateTimeOffset Occurred, bool UsedReceived, bool UsedObserved) ReadTime(LogRecord log, DateTimeOffset received)
    {
        ulong nanos = EffectiveTime(log);
        return nanos == 0 || !TryEventTime(nanos, out DateTimeOffset occurred)
            ? (received, true, false)
            : (occurred, false, log.TimeUnixNano == 0);
    }

    internal static IEnumerable<LogRecord> ReadBatch(byte[] payload) =>
        ExportLogsServiceRequest.Parser.ParseFrom(payload).ResourceLogs
            .SelectMany(resource => resource.ScopeLogs).SelectMany(scope => scope.LogRecords);

    internal static (DateTimeOffset? First, DateTimeOffset? Last) TimeRange(byte[] payload, DateTimeOffset received)
    {
        DateTimeOffset? first = null;
        DateTimeOffset? last = null;
        foreach (LogRecord log in ReadBatch(payload))
        {
            DateTimeOffset at = ReadTime(log, received).Occurred;
            if (first is null || at < first) first = at;
            if (last is null || at > last) last = at;
        }
        return (first, last);
    }

    internal static LogIngestionStatus CheckTimes(ScopeLogs scope, DateTimeOffset approvedAt, DateTimeOffset received)
    {
        if (received < approvedAt || scope.LogRecords.Any(log => EffectiveTime(log) != 0 && TryEventTime(EffectiveTime(log), out DateTimeOffset eventTime) && eventTime < approvedAt))
            return LogIngestionStatus.BeforeApproval;
        if (scope.LogRecords.Any(log => EffectiveTime(log) != 0 && TryEventTime(EffectiveTime(log), out DateTimeOffset eventTime) && eventTime - received > TimeSpan.FromMinutes(5)))
            return LogIngestionStatus.FutureTimestamp;
        return LogIngestionStatus.Accepted;
    }

    private static bool ValidId(ByteString value, int length) => value.Length == 0 || value.Length == length && value.Span.IndexOfAnyExcept((byte)0) >= 0;

    private static ulong EffectiveTime(OpenTelemetry.Proto.Logs.V1.LogRecord value) => value.TimeUnixNano != 0 ? value.TimeUnixNano : value.ObservedTimeUnixNano;

    private static bool TryEventTime(ulong unixNanoseconds, out DateTimeOffset timestamp)
    {
        ulong ticks = unixNanoseconds / 100;
        if (ticks > (ulong)(DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks)) { timestamp = default; return false; }
        timestamp = DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
        return true;
    }
}
