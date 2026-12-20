using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class LogRetention
{
    internal const string CountKey = "vigiloom.exception.count";
    internal const string FirstKey = "vigiloom.exception.first_utc";
    private const int SummaryOverheadLimit = 128;

    internal static bool HasException(LogRecord record) =>
        record.EventName.Equals("exception", StringComparison.OrdinalIgnoreCase) ||
        record.Attributes.Any(IsExceptionField);

    internal static bool IsExceptionField(KeyValue field) =>
        field.Key.Equals("exception", StringComparison.OrdinalIgnoreCase) ||
        field.Key.StartsWith("exception.", StringComparison.OrdinalIgnoreCase) ||
        field.Key.Equals("ExceptionType", StringComparison.OrdinalIgnoreCase) ||
        (field.Key.Equals("ErrorType", StringComparison.OrdinalIgnoreCase) &&
            field.Value?.StringValue.EndsWith("Exception", StringComparison.Ordinal) == true);

    private static bool IsError(LogRecord record)
    {
        if (record.SeverityNumber >= SeverityNumber.Error) return true;
        string text = record.SeverityText.Trim();
        return text.Equals("error", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("critical", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("fatal", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("err", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("crit", StringComparison.OrdinalIgnoreCase);
    }

    internal static (IReadOnlyList<ApplicationLogItem> Stored, ScopeLogs? Recent) Split(
        ScopeLogs scope, DateTimeOffset received, bool useBuffer)
    {
        ScopeLogs? recent = null;
        List<ApplicationLogItem> stored = [];
        Dictionary<(long Minute, LogRecord Identity), Repetitions>? exceptions = null;
        foreach (LogRecord record in scope.LogRecords)
        {
            bool exception = HasException(record);
            if (useBuffer && !exception && !IsError(record))
            {
                recent ??= new() { Scope = scope.Scope, SchemaUrl = scope.SchemaUrl };
                recent.LogRecords.Add(record);
                continue;
            }

            // Only summarize identical exceptions in this resource and scope. Different trace,
            // span, message or attributes always retain their own searchable record.
            if (exception && scope.LogRecords.Count > 1 && record.CalculateSize() <= LogIngestion.MaximumRecordBytes - SummaryOverheadLimit &&
                !record.Attributes.Any(a => a.Key is CountKey or FirstKey))
            {
                LogRecord identity = record.Clone();
                identity.TimeUnixNano = identity.ObservedTimeUnixNano = 0;
                DateTimeOffset at = LogIngestion.ReadTime(record, received).Occurred;
                (long, LogRecord) key = (at.ToUnixTimeSeconds() / 60, identity);
                exceptions ??= [];
                if (exceptions.TryGetValue(key, out Repetitions? group)) group.Add(record, at);
                else exceptions.Add(key, new(record, at));
            }
            else stored.Add(LogIngestion.ToItem(record, received));
        }
        if (exceptions is not null)
            foreach (Repetitions group in exceptions.Values)
                stored.Add(LogIngestion.ToItem(group.Sample(), received));
        return (stored, recent);
    }

    private sealed class Repetitions(LogRecord record, DateTimeOffset at)
    {
        private LogRecord latest = record;
        private DateTimeOffset firstAt = at;
        private DateTimeOffset lastAt = at;
        private int count = 1;

        internal void Add(LogRecord next, DateTimeOffset occurred)
        {
            count++;
            if (occurred < firstAt) firstAt = occurred;
            if (occurred > lastAt) (latest, lastAt) = (next, occurred);
        }

        internal LogRecord Sample()
        {
            if (count == 1) return latest;
            LogRecord sample = latest.Clone();
            sample.Attributes.Add(new KeyValue { Key = CountKey, Value = new() { IntValue = count } });
            sample.Attributes.Add(new KeyValue { Key = FirstKey, Value = new() { StringValue = firstAt.ToString("O") } });
            return sample;
        }
    }
}
