using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Otlp;
using OtlpLog = OpenTelemetry.Proto.Logs.V1.LogRecord;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Produces readable, bounded evidence from the original retained OTLP payload.</summary>
public interface IApplicationLogHistory
{
    Task<TelemetryPage<TelemetryLog, TelemetryContext>> LogsAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to,
        int page, byte[]? traceId, CancellationToken token, Guid? instanceId = null);
}

public sealed class ServiceEvidenceReader(TelemetryHistory history, IApplicationLogHistory remoteLogs,
    IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private static byte[]? ParseTrace(string? traceId)
    {
        if (traceId is null) return null;
        if (traceId.Length != 32) throw new ArgumentException("Invalid trace identifier.", nameof(traceId));
        try { return Convert.FromHexString(traceId); }
        catch (FormatException) { throw new ArgumentException("Invalid trace identifier.", nameof(traceId)); }
    }

    private const int LogPageSize = 25;
    private const int MaxLogPage = 100;

    public async Task<ServiceEvidencePage<ServiceLogEvidence>> LogsAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to, int page, string? traceId, CancellationToken token, Guid? instanceId = null)
    {
        byte[]? traceBytes = ParseTrace(traceId);
        if (serviceId.Version != 7 || from >= to || to - from > TimeSpan.FromDays(31) || page is < 1 or > MaxLogPage ||
            (traceBytes is not null && traceBytes.AsSpan().IndexOfAnyExcept((byte)0) < 0))
            throw new ArgumentException("Invalid application Log query.");

        int skip = (page - 1) * LogPageSize;
        int take = page * LogPageSize + 1;
        (List<ServiceLogEvidence> archive, bool incomplete) = await ArchivedLogsAsync(serviceId, from, to, traceBytes, take, token, instanceId);
        if (archive.Count == 0)
        {
            TelemetryPage<TelemetryLog, TelemetryContext> original =
                await remoteLogs.LogsAsync(serviceId, from, to, page, traceBytes, token, instanceId);
            return new(original.Items.Select(ToEvidence).ToArray(), original.HasMore, original.Truncated) { Incomplete = incomplete };
        }

        // Fetch only the legacy prefix that can contribute to this merged page.
        List<ServiceLogEvidence> legacy = [];
        bool legacyMore;
        bool truncated = false;
        for (int current = 1; ; current++)
        {
            TelemetryPage<TelemetryLog, TelemetryContext> previous =
                await remoteLogs.LogsAsync(serviceId, from, to, current, traceBytes, token, instanceId);
            legacy.AddRange(previous.Items.Select(ToEvidence));
            legacyMore = previous.HasMore;
            truncated |= previous.Truncated;
            if (legacy.Count >= take || !legacyMore || current == MaxLogPage) break;
        }
        ServiceLogEvidence[] items = archive.Concat(legacy).OrderByDescending(x => x.OccurredAt)
            .Skip(skip).Take(LogPageSize).ToArray();
        bool hasMore = archive.Count + legacy.Count > page * LogPageSize || legacyMore;
        return new(items, hasMore && page < MaxLogPage, truncated || hasMore && page == MaxLogPage) { Incomplete = incomplete };
    }

    private async Task<(List<ServiceLogEvidence> Items, bool Incomplete)> ArchivedLogsAsync(Guid serviceId,
        DateTimeOffset from, DateTimeOffset to, byte[]? traceId, int take, CancellationToken token, Guid? instanceId)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        // Reports may arrive after the query window. They cannot precede their event by more than five minutes.
        DateTimeOffset firstReceipt = IncidentEvidenceWorker.FloorMinute(from < DateTimeOffset.UnixEpoch.AddMinutes(5)
            ? DateTimeOffset.UnixEpoch : from.AddMinutes(-5));
        IQueryable<IncidentEvidence> serviceEvidence = db.IncidentEvidence.AsNoTracking().Where(x => x.ServiceId == serviceId);
        if (instanceId.HasValue) serviceEvidence = serviceEvidence.Where(x => x.InstanceId == instanceId || x.Signal == 0);
        // A missing batch has no event time and may contain late data for the selected range.
        bool incomplete = await serviceEvidence.AnyAsync(x => x.Signal == 0 && x.Minute >= firstReceipt &&
            x.Payload == new byte[] { 1 }, token);
        IQueryable<IncidentEvidence> batches = serviceEvidence
            .Where(x => x.Signal == (byte)DiagnosticSignal.Log && x.Minute >= firstReceipt &&
                (x.LastLogAt == null || x.LastLogAt >= from && x.FirstLogAt < to))
            .OrderByDescending(x => x.LastLogAt == null).ThenByDescending(x => x.LastLogAt).ThenByDescending(x => x.RowId);
        PriorityQueue<ServiceLogEvidence, (DateTimeOffset Time, long Batch, int Record)> newest = new();
        await foreach (IncidentEvidence batch in batches.AsAsyncEnumerable().WithCancellation(token))
        {
            if (batch.LastLogAt is DateTimeOffset batchEnd && newest.Count == take &&
                newest.TryPeek(out _, out (DateTimeOffset Time, long Batch, int Record) cutoff) &&
                batchEnd < cutoff.Time) break;
            int ordinal = 0;
            DateTimeOffset receipt = batch.ReceivedAt ?? batch.Minute;
            foreach (OtlpLog log in LogIngestion.ReadBatch(batch.Payload))
            {
                ordinal++;
                if (traceId is not null && !log.TraceId.Span.SequenceEqual(traceId)) continue;
                (DateTimeOffset occurred, bool received, bool observed) = LogIngestion.ReadTime(log, receipt);
                bool approximate = received && batch.ReceivedAt is null;
                if ((approximate ? occurred.AddMinutes(1) <= from : occurred < from) || occurred >= to) continue;
                (DateTimeOffset, long, int) rank = (occurred, batch.RowId, ordinal);
                if (newest.Count == take && newest.TryPeek(out _, out (DateTimeOffset, long, int) oldest) &&
                    rank.CompareTo(oldest) <= 0) continue;
                (string body, bool shortened) = LogBodyFormatter.Format(log.Body);
                ServiceLogEvidence item = new(occurred, receipt, received, observed, batch.InstanceId, log.SeverityText,
                    body, shortened, log.TraceId.IsEmpty ? null : Convert.ToHexStringLower(log.TraceId.Span),
                    log.SpanId.IsEmpty ? null : Convert.ToHexStringLower(log.SpanId.Span)) { ReceivedTimeApproximate = approximate };
                if (newest.Count == take) newest.EnqueueDequeue(item, rank);
                else newest.Enqueue(item, rank);
            }
        }
        List<ServiceLogEvidence> items = new(newest.Count);
        while (newest.TryDequeue(out ServiceLogEvidence? item, out _)) items.Add(item);
        items.Reverse();
        return (items, incomplete);
    }

    private static ServiceLogEvidence ToEvidence(TelemetryLog item)
    {
        OtlpLog log = OtlpLog.Parser.ParseFrom(item.Record);
        (string text, bool truncated) = LogBodyFormatter.Format(log.Body);
        return new(item.OccurredAt, item.ReceivedAt, item.UsedReceivedTime, item.UsedObservedTime, item.InstanceId,
            log.SeverityText, text, truncated, item.TraceId, item.SpanId);
    }

    /// <summary>Formats one retained OTLP log body with the same bounds as service evidence.</summary>
    public static (string Text, bool Truncated) FormatLogBody(byte[] payload) =>
        LogBodyFormatter.Format(OtlpLog.Parser.ParseFrom(payload).Body);

    public async Task<ServiceEvidencePage<ServiceTraceEvidence>> TracesAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to, int page, CancellationToken token, Guid? instanceId = null, string? traceId = null)
    {
        byte[]? trace = ParseTrace(traceId);
        TelemetryPage<TelemetrySpan, TelemetryContext> result = await history.TracesAsync(serviceId, from, to, page, trace, token, instanceId);
        List<ServiceTraceEvidence> items = new(result.Items.Count);
        foreach (TelemetrySpan? item in result.Items)
        {
            OtlpSpan span = OtlpSpan.Parser.ParseFrom(item.Span);
            items.Add(new(item.StartedAt, item.EndedAt, item.ReceivedAt, item.InstanceId,
                span.Name, span.Status?.Code.ToString() ?? "Unset", item.TraceId, item.SpanId, item.ParentSpanId));
        }
        return new(items, result.HasMore, result.Truncated);
    }
}
