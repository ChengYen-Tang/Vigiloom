using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

/// <summary>Reduces admitted OTLP data while holding the existing service write lock.</summary>
internal static class StabilityMetricWriter
{
    internal static async Task RecordAsync(ServiceObservabilityDbContext db, Guid sourceId, Guid serviceId,
        Guid? instanceId, ResourceMetrics resource, ScopeMetrics scope, MetricIngestion.MetricGroup group,
        DateTimeOffset receivedAt, StabilityOptions options, CancellationToken token)
    {
        Metric metric = group.Metadata;
        if (metric.Name is not ("http.server.request.duration" or "process.cpu.utilization" or
            "process.memory.usage" or "process.memory.working_set")) return;
        bool isHttp = metric.Name == "http.server.request.duration" && metric.Histogram is not null && metric.Unit == "s";
        StabilityServiceState? state = isHttp
            ? db.StabilityServiceStates.Local.FirstOrDefault(x => x.ServiceId == serviceId)
                ?? await db.StabilityServiceStates.SingleOrDefaultAsync(x => x.ServiceId == serviceId, token)
            : null;
        // Only a committed boundary excludes legacy minutes. The first export can span several scopes or instances.
        DateTimeOffset? committedBoundary = state is null || db.Entry(state).State == EntityState.Added
            ? null : db.Entry(state).Property(x => x.FirstHttpMinute).OriginalValue;

        foreach (MetricIngestion.MetricValue value in group.Points.OrderBy(x => x.Time))
        {
            DateTimeOffset at = DateTimeOffset.UnixEpoch.AddTicks((long)(value.Time / 100));
            if (at < receivedAt.AddDays(-2)) continue;
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(at);
            if (value.Message is HistogramDataPoint && value.Time % 60_000_000_000 == 0)
                minute = minute.AddMinutes(-1);
            if (minute.AddMinutes(1) <= receivedAt.AddDays(-2)) continue;
            // Legacy history owns the earlier minutes. A late export remains available in the diagnostic buffer.
            if (minute < committedBoundary) continue;

            (IEnumerable<KeyValue> attributes, byte[] payload) = value.Message switch
            {
                HistogramDataPoint point => (point.Attributes, Compact(point)),
                NumberDataPoint point => (point.Attributes, point.ToByteArray()),
                _ => ([], [])
            };
            if (payload.Length == 0 || !MetricSeriesIdentity.TryCreate(sourceId, serviceId, instanceId,
                resource.Resource, scope.Scope, resource.SchemaUrl, scope.SchemaUrl, metric, attributes,
                out MetricSeriesIdentity? identity) || identity is null) continue;

            byte[] hash = identity.Fingerprint.ToByteArray();
            StabilityMetricCursor? cursor = db.StabilityMetricCursors.Local.FirstOrDefault(
                x => x.ServiceId == serviceId && x.SeriesHash.AsSpan().SequenceEqual(hash))
                ?? await db.StabilityMetricCursors.SingleOrDefaultAsync(x => x.ServiceId == serviceId && x.SeriesHash == hash, token);
            if (cursor is not null && at == cursor.LastAt && cursor.Point.AsSpan().SequenceEqual(payload))
                continue;

            StabilityMetric? summary = db.StabilityMetrics.Local.FirstOrDefault(x =>
                x.ServiceId == serviceId && x.InstanceId == instanceId && x.Start == minute && !x.Daily)
                ?? await db.StabilityMetrics.SingleOrDefaultAsync(x =>
                    x.ServiceId == serviceId && x.InstanceId == instanceId && x.Start == minute && !x.Daily, token);
            if (summary is null)
            {
                summary = new() { ServiceId = serviceId, InstanceId = instanceId, Start = minute };
                db.StabilityMetrics.Add(summary);
            }

            // Late points can improve retained history. Flag timing gaps and leave older alert transitions settled.
            summary.Incomplete |= minute.AddMinutes(2) < receivedAt;
            if (cursor is not null && cursor.LastAt >= at) { summary.Incomplete = true; continue; }
            byte[]? previous = cursor?.Point;
            if (isHttp && value.Message is HistogramDataPoint histogram)
            {
                AddHistogram(summary, histogram, previous, metric.Histogram!.AggregationTemporality);
                if (summary.HasHttpData && (state?.FirstHttpMinute is null || minute < state.FirstHttpMinute))
                {
                    if (state is null)
                    {
                        state = new() { ServiceId = serviceId };
                        db.StabilityServiceStates.Add(state);
                    }
                    state.FirstHttpMinute = minute;
                }
            }
            else if (value.Message is NumberDataPoint number && metric.Gauge is not null && number.Flags == 0)
                AddLoad(summary, metric, number);
            summary.Abnormal = options.Evaluate(summary.Requests, summary.RequestsWithStatus, summary.Errors,
                summary.Seconds, summary.PeakCpu, summary.PeakMemory).Exceeded != StabilityThresholds.None;

            if (cursor is null)
            {
                cursor = new() { ServiceId = serviceId, InstanceId = instanceId, SeriesHash = hash };
                db.StabilityMetricCursors.Add(cursor);
            }
            cursor.LastAt = at;
            cursor.Point = payload;
        }
    }

    private static void AddLoad(StabilityMetric summary, Metric metric, NumberDataPoint point)
    {
        double number = point.ValueCase switch
        {
            NumberDataPoint.ValueOneofCase.AsDouble => point.AsDouble,
            NumberDataPoint.ValueOneofCase.AsInt => point.AsInt,
            _ => double.NaN
        };
        if (!double.IsFinite(number) || number < 0) return;
        if (metric.Name == "process.cpu.utilization" && metric.Unit == "1")
            summary.PeakCpu = Math.Max(summary.PeakCpu ?? number, number);
        if (metric.Name is "process.memory.usage" or "process.memory.working_set" && metric.Unit == "By")
            summary.PeakMemory = Math.Max(summary.PeakMemory ?? number, number);
    }

    private static void AddHistogram(StabilityMetric summary, HistogramDataPoint point, byte[]? previous,
        AggregationTemporality temporality)
    {
        if (point.Flags != 0 || !point.HasSum || !HistogramValidation.Valid(point, out _) || point.Count > long.MaxValue ||
            point.Sum < 0 || point.TimeUnixNano <= point.StartTimeUnixNano || point.StartTimeUnixNano == 0)
        {
            summary.Incomplete = true;
            return;
        }

        HistogramDataPoint? prior = previous is null ? null : HistogramDataPoint.Parser.ParseFrom(previous);
        ulong start = point.StartTimeUnixNano, count = point.Count;
        double seconds = point.Sum;
        double[] bounds = point.ExplicitBounds.ToArray();
        long[]? counts = point.BucketCounts.Count == 0 ? null : point.BucketCounts.Select(x => (long)x).ToArray();
        if (temporality == AggregationTemporality.Cumulative && prior?.StartTimeUnixNano == start)
        {
            if (prior.Count > count || prior.Sum > seconds || !prior.HasSum || prior.Flags != 0)
            {
                summary.Incomplete = true;
                return;
            }
            start = prior.TimeUnixNano;
            count -= prior.Count;
            seconds -= prior.Sum;
            if (counts is not null)
            {
                if (!point.ExplicitBounds.SequenceEqual(prior.ExplicitBounds) || prior.BucketCounts.Count != counts.Length)
                    counts = null;
                else
                    for (int index = 0; index < counts.Length; index++)
                    {
                        if ((ulong)counts[index] < prior.BucketCounts[index]) { counts = null; break; }
                        counts[index] -= (long)prior.BucketCounts[index];
                    }
            }
        }
        else if (temporality is not (AggregationTemporality.Delta or AggregationTemporality.Cumulative) ||
            prior is not null && prior.TimeUnixNano > start)
        {
            summary.Incomplete = true;
            return;
        }
        // Attribute each observed interval to the minute in which it ends.
        // A long export gap makes the minute incomplete even when its totals are usable.
        if (point.TimeUnixNano - start > 90_000_000_000)
        {
            summary.Incomplete = true;
            return;
        }
        long requests = (long)count;
        if (summary.Requests > long.MaxValue - requests || !double.IsFinite(summary.Seconds + seconds))
        {
            summary.Incomplete = true;
            return;
        }
        if (requests > 0) summary.Distribution = MetricDistribution.Merge(summary.Distribution,
            counts is null ? null : new(bounds, counts), summary.Requests);
        summary.HasHttpData = true;
        summary.Requests += requests;
        summary.Seconds += seconds;
        bool? error = ServiceHttpMetricsReader.IsError(point.Attributes);
        if (error.HasValue) summary.RequestsWithStatus += requests;
        if (error == true) summary.Errors += requests;
    }

    private static byte[] Compact(HistogramDataPoint point)
    {
        HistogramDataPoint stored = new() { StartTimeUnixNano = point.StartTimeUnixNano, TimeUnixNano = point.TimeUnixNano,
            Count = point.Count, Flags = point.Flags };
        if (point.HasSum) stored.Sum = point.Sum;
        stored.ExplicitBounds.Add(point.ExplicitBounds);
        stored.BucketCounts.Add(point.BucketCounts);
        return stored.ToByteArray();
    }
}
