using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Collector.Trace.V1;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class TraceEvidenceReader
{
    internal static async Task<ServiceEvidencePage<ServiceTraceEvidence>> ReadAsync(
        IDbContextFactory<ServiceObservabilityDbContext> contexts, Guid serviceId, DateTimeOffset from,
        DateTimeOffset to, int page, byte[]? traceId, Guid? instanceId, CancellationToken token)
    {
        TraceHistory.Validate(serviceId, from, to, page, traceId);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        int take = page * TraceHistory.PageSize + 1;
        PriorityQueue<ServiceTraceEvidence, (DateTimeOffset Start, long Row, int Index)> newest = new();
        HashSet<(string Trace, string Span)> seen = [];

        // An error or slow span can also be in the incident archive. Prefer its indexed copy.
        IOrderedQueryable<TraceSpan> indexed = TraceHistory.Filter(db, serviceId, from, to, traceId, instanceId)
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.RowId);
        await foreach (TraceSpan row in indexed.AsAsyncEnumerable().WithCancellation(token))
        {
            Add(OtlpSpan.Parser.ParseFrom(row.SpanPayload), row.StartedAt, row.EndedAt, row.ReceivedAt,
                row.InstanceId, row.RowId, 0);
            if (newest.Count == take) break;
        }

        (IQueryable<IncidentEvidence> archive, bool incomplete) =
            await ServiceEvidenceReader.ArchiveAsync(db, serviceId, from, to, instanceId, token);
        IOrderedQueryable<IncidentEvidence> batches = archive.Where(x => x.Signal == (byte)DiagnosticSignal.Trace)
            .OrderByDescending(x => x.Minute).ThenByDescending(x => x.RowId);
        await foreach (IncidentEvidence batch in batches.AsAsyncEnumerable().WithCancellation(token))
        {
            // Even the last second of this receipt minute plus permitted clock skew is too old.
            if (newest.Count == take && newest.Peek().StartedAt - batch.Minute >= TimeSpan.FromMinutes(6)) break;
            int ordinal = 0;
            foreach (OtlpSpan span in ExportTraceServiceRequest.Parser.ParseFrom(batch.Payload).ResourceSpans
                .SelectMany(resource => resource.ScopeSpans).SelectMany(scope => scope.Spans))
            {
                ordinal++;
                if (traceId is not null && !span.TraceId.Span.SequenceEqual(traceId)) continue;
                if (!TraceIngestion.TryTime(span.StartTimeUnixNano, out DateTimeOffset start) || start < from || start >= to ||
                    !TraceIngestion.TryTime(span.EndTimeUnixNano, out DateTimeOffset end)) continue;
                Add(span, start, end, batch.ReceivedAt ?? batch.Minute, batch.InstanceId, batch.RowId, ordinal);
            }
        }

        bool more = newest.Count == take;
        List<ServiceTraceEvidence> items = new(TraceHistory.PageSize);
        if (more) newest.Dequeue();
        while (newest.Count > (page - 1) * TraceHistory.PageSize) items.Add(newest.Dequeue());
        items.Reverse();
        return new(items, more && page < TraceHistory.MaximumPage, more && page == TraceHistory.MaximumPage)
            { Incomplete = incomplete };

        void Add(OtlpSpan span, DateTimeOffset start, DateTimeOffset end, DateTimeOffset receipt, Guid? instance,
            long rowId, int ordinal)
        {
            (DateTimeOffset, long, int) rank = (start, rowId, ordinal);
            if (newest.Count == take && newest.TryPeek(out _, out (DateTimeOffset, long, int) oldest) &&
                rank.CompareTo(oldest) <= 0) return;
            string trace = Convert.ToHexStringLower(span.TraceId.Span);
            string id = Convert.ToHexStringLower(span.SpanId.Span);
            if (!seen.Add((trace, id))) return;
            if (newest.Count == take)
            {
                ServiceTraceEvidence removed = newest.Dequeue();
                seen.Remove((removed.TraceId, removed.SpanId));
            }
            newest.Enqueue(new(start, end, receipt, instance, span.Name, span.Status?.Code.ToString() ?? "Unset",
                trace, id, span.ParentSpanId.IsEmpty ? null : Convert.ToHexStringLower(span.ParentSpanId.Span)), rank);
        }
    }
}
