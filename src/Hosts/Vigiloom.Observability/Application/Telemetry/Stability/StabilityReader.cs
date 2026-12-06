using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Otlp;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed class StabilityReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal async Task<ServiceHttpMetrics> ReadRangeAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to,
        HttpMetricRangeReader legacy, CancellationToken token)
    {
        ServiceHttpMetrics? current = await ReadAsync(serviceId, from, to, token);
        return current is null ? await legacy.ReadAsync(serviceId, from, to, token)
            : await WithLegacyAsync(current, serviceId, from, to, legacy, token);
    }

    internal async Task<ServiceHttpMetrics> WithLegacyAsync(ServiceHttpMetrics current, Guid serviceId,
        DateTimeOffset from, DateTimeOffset to, HttpMetricRangeReader legacy, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset? boundary = await db.StabilityServiceStates.AsNoTracking().Where(x => x.ServiceId == serviceId)
            .Select(x => x.FirstHttpMinute).SingleOrDefaultAsync(token);
        DateTimeOffset cutover = boundary ?? current.ObservedFrom ?? to;
        DateTimeOffset legacyEnd = cutover < to ? cutover : to;
        if (legacyEnd <= from) return current;
        ServiceHttpMetrics earlier = await legacy.ReadAsync(serviceId, from, legacyEnd, token);
        if (earlier.State != "Available" || earlier.RequestCount is not long previousCount || previousCount <= 0)
            return current;
        long recentCount = current.RequestCount.GetValueOrDefault();
        long count = checked(previousCount + recentCount);
        return current with
        {
            ObservedFrom = earlier.ObservedFrom is DateTimeOffset earlierStart && earlierStart < current.ObservedFrom
                ? earlierStart : current.ObservedFrom,
            RequestCount = count,
            MeanDurationMilliseconds = Weighted(earlier.MeanDurationMilliseconds, previousCount,
                current.MeanDurationMilliseconds, recentCount, count),
            ErrorRatio = Weighted(earlier.ErrorRatio, previousCount, current.ErrorRatio, recentCount, count),
            P95Milliseconds = null,
            P99Milliseconds = null,
            Incomplete = true
        };
    }

    private static double? Weighted(double? earlier, long previousCount, double? recent, long recentCount, long total) =>
        earlier is double value && (recentCount == 0 || recent.HasValue)
            ? (value * previousCount + recent.GetValueOrDefault() * recentCount) / total : null;

    internal async Task<ServiceHttpMetrics?> ReadAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to,
        CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<StabilityMetric> rows = db.StabilityMetrics.AsNoTracking().Where(x => x.ServiceId == serviceId);
        DateTimeOffset fromDay = new(from.UtcDateTime.Date);
        // Include a daily row intersecting the range and report the actual included period.
        IQueryable<StabilityMetric> days = rows.Where(x => x.Daily && x.Start >= fromDay && x.Start < to);
        IQueryable<StabilityMetric> minutes = rows.Where(x => !x.Daily && x.Start >= from && x.Start < to &&
            !days.Any(day => day.InstanceId == x.InstanceId && x.Start >= day.Start && x.Start < day.Start.AddDays(1)));
        StabilityMetric total = new();
        DateTimeOffset? first = null, last = null;
        bool daily = false, minute = false;
        Dictionary<Guid, DateTimeOffset> coveredThrough = [];
        bool incomplete = false;
        SortedDictionary<(DateTimeOffset Start, bool Daily), StabilityMetric> buckets = [];
        await foreach (StabilityMetric row in days.Concat(minutes).OrderBy(x => x.Start).AsAsyncEnumerable().WithCancellation(token))
        {
            StabilityMetricRetention.Add(total, row);
            (DateTimeOffset, bool) bucketKey = (row.Start, row.Daily);
            if (!buckets.TryGetValue(bucketKey, out StabilityMetric? bucket))
                buckets.Add(bucketKey, bucket = new() { Start = row.Start, Daily = row.Daily });
            StabilityMetricRetention.Add(bucket, row);
            DateTimeOffset end = row.Daily ? row.Start.AddDays(1) : row.Start.AddMinutes(1);
            Guid instanceKey = row.InstanceId.GetValueOrDefault();
            DateTimeOffset expected = coveredThrough.GetValueOrDefault(instanceKey, from);
            incomplete |= row.Start > expected;
            coveredThrough[instanceKey] = end;
            if (first is null || row.Start < first) first = row.Start;
            if (last is null || end > last) last = end;
            daily |= row.Daily;
            minute |= !row.Daily;
        }
        if (first is null) return null;
        MetricDistribution? distribution = total.Distribution is null ? null :
            JsonSerializer.Deserialize<MetricDistribution>(total.Distribution);
        const int incidentMinuteLimit = 1000;
        IQueryable<StabilityMetric> retainedMinutes = rows.Where(x => !x.Daily && x.Start >= from && x.Start < to &&
            days.Any(day => day.InstanceId == x.InstanceId && x.Start >= day.Start && x.Start < day.Start.AddDays(1)));
        DateTimeOffset[] incidentStarts = await retainedMinutes.Where(x => x.Abnormal).Select(x => x.Start).Distinct()
            .OrderByDescending(x => x).Take(incidentMinuteLimit + 1).ToArrayAsync(token);
        DateTimeOffset[] shownMinutes = incidentStarts.Take(incidentMinuteLimit).ToArray();
        Dictionary<DateTimeOffset, StabilityMetric> incident = [];
        if (shownMinutes.Length > 0)
            await foreach (StabilityMetric row in retainedMinutes.Where(x => shownMinutes.Contains(x.Start))
                .AsAsyncEnumerable().WithCancellation(token))
            {
                if (!incident.TryGetValue(row.Start, out StabilityMetric? aggregate))
                    incident.Add(row.Start, aggregate = new() { Start = row.Start });
                StabilityMetricRetention.Add(aggregate, row);
            }
        return new("Available", first, last, total.HasHttpData ? total.Requests : null,
            total.Requests > 0 ? total.Seconds / total.Requests * 1000 : null,
            total.Requests > 0 && total.Requests == total.RequestsWithStatus ? (double)total.Errors / total.Requests : null)
        {
            Resolution = daily ? minute ? "Mixed" : "Day" : "Minute",
            Incomplete = total.Incomplete || incomplete || coveredThrough.Values.Any(end => end < to),
            Abnormal = total.Abnormal,
            P95Milliseconds = distribution?.Percentile(total.Requests, 0.95),
            P99Milliseconds = distribution?.Percentile(total.Requests, 0.99),
            PeakCpuUtilization = total.PeakCpu,
            PeakMemoryBytes = total.PeakMemory,
            Buckets = buckets.Values.Select(ToBucket).ToArray(),
            IncidentMinutes = incident.OrderBy(x => x.Key).Select(x => ToBucket(x.Value)).ToArray(),
            IncidentMinutesTruncated = incidentStarts.Length > incidentMinuteLimit
        };
    }

    private static ServiceStabilityBucket ToBucket(StabilityMetric row) => new(row.Start, row.Daily, row.HasHttpData || row.Requests > 0 ? row.Requests : null,
        row.Requests == row.RequestsWithStatus && row.Requests > 0 ? row.Errors : null,
        row.Requests > 0 ? row.Seconds * 1000 / row.Requests : null, row.Abnormal, row.Incomplete)
    {
        P95Milliseconds = row.Distribution is not null
            ? JsonSerializer.Deserialize<MetricDistribution>(row.Distribution)?.Percentile(row.Requests, 0.95) : null
    };

    internal async Task<ServiceEvidencePage<ServiceIncidentEvidence>> EvidenceAsync(Guid serviceId, DateTimeOffset from,
        DateTimeOffset to, int page, CancellationToken token)
    {
        const int pageSize = 5;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<IncidentEvidence> range = db.IncidentEvidence.AsNoTracking()
            .Where(x => x.ServiceId == serviceId && x.Minute >= from && x.Minute < to);
        IncidentEvidence[] rows = await range.Where(x => x.Signal != 0)
            .OrderByDescending(x => x.Minute).ThenByDescending(x => x.RowId).Skip((page - 1) * pageSize)
            .Take(pageSize + 1).ToArrayAsync(token);
        bool incomplete = await range.AnyAsync(x => x.Signal == 0 && x.Payload == new byte[] { 1 }, token);
        List<ServiceIncidentEvidence> entries = [];
        foreach (IncidentEvidence row in rows.Take(pageSize))
        {
            switch ((DiagnosticSignal)row.Signal)
            {
                case DiagnosticSignal.Trace:
                    OpenTelemetry.Proto.Trace.V1.Span[] spans = ExportTraceServiceRequest.Parser.ParseFrom(row.Payload).ResourceSpans
                        .SelectMany(x => x.ScopeSpans).SelectMany(x => x.Spans).ToArray();
                    foreach (OpenTelemetry.Proto.Trace.V1.Span span in spans.Take(24))
                        entries.Add(new(row.Minute, row.InstanceId, "Trace",
                            $"{span.Name} 繚 {span.Status?.Code.ToString() ?? "Unset"}",
                            Convert.ToHexStringLower(span.TraceId.Span)));
                    incomplete |= spans.Length > 24;
                    break;
                case DiagnosticSignal.Log:
                    OpenTelemetry.Proto.Logs.V1.LogRecord[] logs = LogIngestion.ReadBatch(row.Payload).Take(25).ToArray();
                    foreach (OpenTelemetry.Proto.Logs.V1.LogRecord log in logs.Take(24))
                    {
                        (string body, bool truncated) = LogBodyFormatter.Format(log.Body);
                        incomplete |= truncated;
                        entries.Add(new(row.Minute, row.InstanceId, "Log", body,
                            log.TraceId.IsEmpty ? null : Convert.ToHexStringLower(log.TraceId.Span)));
                    }
                    incomplete |= logs.Length > 24;
                    break;
                case DiagnosticSignal.Metric:
                    foreach (Metric metric in ExportMetricsServiceRequest.Parser.ParseFrom(row.Payload)
                        .ResourceMetrics.SelectMany(x => x.ScopeMetrics).SelectMany(x => x.Metrics))
                    {
                        string description = metric.DataCase switch
                        {
                            Metric.DataOneofCase.Gauge => DescribeNumber(metric, metric.Gauge.DataPoints.MaxBy(x => x.TimeUnixNano)),
                            Metric.DataOneofCase.Sum => DescribeNumber(metric, metric.Sum.DataPoints.MaxBy(x => x.TimeUnixNano)),
                            Metric.DataOneofCase.Histogram => DescribeHistogram(metric),
                            _ => metric.Name
                        };
                        entries.Add(new(row.Minute, row.InstanceId, "Metric", description, null));
                    }
                    break;
            }
        }
        return new(entries, rows.Length > pageSize && page < 100, incomplete || rows.Length > pageSize && page == 100);
    }

    private static string DescribeNumber(Metric metric, NumberDataPoint? point) => point?.ValueCase switch
    {
        NumberDataPoint.ValueOneofCase.AsDouble => $"{metric.Name} · {point.AsDouble:G} {metric.Unit}",
        NumberDataPoint.ValueOneofCase.AsInt => $"{metric.Name} · {point.AsInt:G} {metric.Unit}",
        _ => metric.Name
    };

    private static string DescribeHistogram(Metric metric) =>
        metric.Histogram.DataPoints.MaxBy(x => x.TimeUnixNano) is { HasSum: true, Count: > 0 } point
            ? $"{metric.Name} · n={point.Count:G}, μ={point.Sum / point.Count:G4} {metric.Unit}"
            : metric.Name;
}
