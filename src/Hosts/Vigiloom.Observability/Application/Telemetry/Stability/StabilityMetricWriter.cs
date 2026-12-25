using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

/// <summary>Indexes tracked rows once per export under the existing service write lock.</summary>
internal sealed class StabilityMetricWriter(ServiceObservabilityDbContext db)
{
    private Dictionary<(Guid ServiceId, ByteString Hash), StabilityMetricCursor>? cursors;
    private Dictionary<(Guid ServiceId, Guid? InstanceId, DateTimeOffset Start), StabilityMetric>? minutes;

    private readonly record struct PreparedPoint(IMessage Message, DateTimeOffset At, DateTimeOffset Minute, ByteString Hash);

    internal async Task RecordAsync(Guid sourceId, Guid serviceId,
        Guid? instanceId, ResourceMetrics resource, ScopeMetrics scope, MetricIngestion.MetricGroup group,
        DateTimeOffset receivedAt, StabilityOptions options, CancellationToken token)
    {
        Metric metric = group.Metadata;
        if (metric.Name is not ("http.server.request.duration" or "process.cpu.utilization" or
            "process.memory.usage" or "process.memory.working_set")) return;
        MetricSeriesIdentity.PreparedDescriptor? descriptor = null;
        if (group.Points.Length > 1)
        {
            descriptor = MetricSeriesIdentity.Prepare(resource.Resource, scope.Scope, resource.SchemaUrl, scope.SchemaUrl, metric);
            if (descriptor is null) return;
        }
        bool isHttp = metric.Name == "http.server.request.duration" && metric.Histogram is not null && metric.Unit == "s";
        bool isDelta = isHttp && metric.Histogram!.AggregationTemporality == AggregationTemporality.Delta;
        DateTimeOffset cutoff = receivedAt.AddDays(-2);
        ulong cutoffNanos = (ulong)Math.Max(0, (cutoff - DateTimeOffset.UnixEpoch).Ticks) * 100;
        Dictionary<StabilityMetricCursor, DeltaIntervals> deltaCursors = [];
        StabilityServiceState? state = isHttp
            ? await db.StabilityServiceStates.FindAsync([serviceId], token)
            : null;
        // Only a committed boundary excludes legacy minutes. The first export can span several scopes or instances.
        DateTimeOffset? committedBoundary = state is null || db.Entry(state).State == EntityState.Added
            ? null : db.Entry(state).Property(x => x.FirstHttpMinute).OriginalValue;

        List<PreparedPoint> points = new(group.Points.Length);
        foreach (MetricIngestion.MetricValue value in group.Points.OrderBy(x => x.Time))
        {
            token.ThrowIfCancellationRequested();
            DateTimeOffset at = DateTimeOffset.UnixEpoch.AddTicks((long)(value.Time / 100));
            if (at < cutoff) continue;
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(at);
            if (value.Message is HistogramDataPoint && value.Time % 60_000_000_000 == 0)
                minute = minute.AddMinutes(-1);
            if (minute.AddMinutes(1) <= cutoff) continue;
            // Legacy history owns the earlier minutes. A late export remains available in the diagnostic buffer.
            if (minute < committedBoundary) continue;

            IEnumerable<KeyValue>? attributes = value.Message switch
            {
                HistogramDataPoint point => point.Attributes,
                NumberDataPoint point => point.Attributes,
                _ => null
            };
            if (attributes is null) continue;
            MetricSeriesIdentity? identity;
            bool identified = descriptor is null
                ? MetricSeriesIdentity.TryCreate(sourceId, serviceId, instanceId, resource.Resource, scope.Scope,
                    resource.SchemaUrl, scope.SchemaUrl, metric, attributes, out identity)
                : descriptor.TryCreate(sourceId, serviceId, instanceId, attributes, out identity);
            if (!identified || identity is null) continue;

            points.Add(new(value.Message, at, minute, identity.Fingerprint));
        }

        if (points.Count == 0) return;
        cursors ??= db.StabilityMetricCursors.Local.ToDictionary(x => (x.ServiceId, ByteString.CopyFrom(x.SeriesHash)));
        await LoadCursorsAsync(serviceId, points, token);
        foreach (PreparedPoint value in points)
        {
            token.ThrowIfCancellationRequested();
            DateTimeOffset at = value.At;
            DateTimeOffset minute = value.Minute;
            byte[]? payload = value.Message switch
            {
                HistogramDataPoint when isDelta => null,
                HistogramDataPoint point => Compact(point),
                _ => value.Message.ToByteArray()
            };
            if (payload is { Length: 0 }) continue;
            (Guid, ByteString) series = (serviceId, value.Hash);
            cursors.TryGetValue(series, out StabilityMetricCursor? cursor);
            if (payload is not null && cursor is not null && at == cursor.LastAt && cursor.Point.AsSpan().SequenceEqual(payload))
                continue;

            int insertion = 0;
            bool overlaps = false;
            DeltaIntervals? intervals = null;
            if (isDelta && value.Message is HistogramDataPoint delta && delta.TimeUnixNano > delta.StartTimeUnixNano)
            {
                if (cursor is null) intervals = new();
                else if (!deltaCursors.TryGetValue(cursor, out intervals))
                    deltaCursors.Add(cursor, intervals = DeltaIntervals.Read(cursor, cutoffNanos));
                bool covered;
                (insertion, overlaps, covered) = intervals.Find(delta.StartTimeUnixNano, delta.TimeUnixNano);
                if (covered) continue;
            }

            StabilityMetric summary = await GetMinuteAsync(serviceId, instanceId, minute, token);

            // Late points can improve retained history without reopening settled alert transitions.
            summary.Incomplete |= minute.AddMinutes(2) < receivedAt;
            if (overlaps || !isDelta && cursor is not null && cursor.LastAt >= at)
            { summary.Incomplete = true; continue; }
            if (isHttp && value.Message is HistogramDataPoint histogram)
            {
                bool added = AddHistogram(summary, histogram, isDelta ? null : cursor?.Point, metric.Histogram!.AggregationTemporality);
                if (isDelta)
                {
                    if (!added) continue;
                    intervals!.Add(insertion, histogram.StartTimeUnixNano, histogram.TimeUnixNano);
                }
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
                cursor = new() { ServiceId = serviceId, InstanceId = instanceId, SeriesHash = value.Hash.ToByteArray() };
                db.StabilityMetricCursors.Add(cursor);
                cursors.Add(series, cursor);
            }
            if (at > cursor.LastAt)
            {
                cursor.LastAt = at;
                intervals?.LatestPoint = (HistogramDataPoint)value.Message;
            }
            if (intervals is not null) deltaCursors[cursor] = intervals;
            else if (payload is not null) cursor.Point = payload;
        }
        foreach ((StabilityMetricCursor cursor, DeltaIntervals intervals) in deltaCursors)
        {
            if (!intervals.Changed) continue;
            cursor.DeltaIntervals = intervals.Write();
            // Keep the latest point readable by versions that predate interval tracking.
            if (intervals.LatestPoint is { } latest) cursor.Point = Compact(latest);
        }
    }

    private async Task LoadCursorsAsync(Guid serviceId, List<PreparedPoint> points, CancellationToken token)
    {
        // Keep the SQL parameter count bounded even for a full 10,000-point export.
        IEnumerable<byte[]> missing = points.Select(p => p.Hash).Distinct()
            .Where(hash => !cursors!.ContainsKey((serviceId, hash))).Select(hash => hash.ToByteArray());
        foreach (byte[][] batch in missing.Chunk(512))
        {
            StabilityMetricCursor[] stored = await db.StabilityMetricCursors
                .Where(x => x.ServiceId == serviceId && batch.Contains(x.SeriesHash)).ToArrayAsync(token);
            foreach (StabilityMetricCursor cursor in stored)
                cursors!.Add((serviceId, ByteString.CopyFrom(cursor.SeriesHash)), cursor);
        }
    }

    private async ValueTask<StabilityMetric> GetMinuteAsync(Guid serviceId, Guid? instanceId,
        DateTimeOffset minute, CancellationToken token)
    {
        minutes ??= db.StabilityMetrics.Local.Where(x => !x.Daily).ToDictionary(x => (x.ServiceId, x.InstanceId, x.Start));
        (Guid, Guid?, DateTimeOffset) bucket = (serviceId, instanceId, minute);
        if (minutes.TryGetValue(bucket, out StabilityMetric? summary)) return summary;

        summary = await db.StabilityMetrics.SingleOrDefaultAsync(x =>
            x.ServiceId == serviceId && x.InstanceId == instanceId && x.Start == minute && !x.Daily, token);
        if (summary is null)
        {
            summary = new() { ServiceId = serviceId, InstanceId = instanceId, Start = minute };
            db.StabilityMetrics.Add(summary);
        }
        minutes.Add(bucket, summary);
        return summary;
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

    private static bool AddHistogram(StabilityMetric summary, HistogramDataPoint point, byte[]? previous,
        AggregationTemporality temporality)
    {
        if (point.Flags != 0 || !point.HasSum || !HistogramValidation.Valid(point, out _) || point.Count > long.MaxValue ||
            point.Sum < 0 || point.TimeUnixNano <= point.StartTimeUnixNano || point.StartTimeUnixNano == 0)
        {
            summary.Incomplete = true;
            return false;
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
                return false;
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
            return false;
        }
        // Attribute each observed interval to the minute in which it ends.
        // A long export gap makes the minute incomplete even when its totals are usable.
        if (point.TimeUnixNano - start > 90_000_000_000)
        {
            summary.Incomplete = true;
            return false;
        }
        long requests = (long)count;
        if (summary.Requests > long.MaxValue - requests || !double.IsFinite(summary.Seconds + seconds))
        {
            summary.Incomplete = true;
            return false;
        }
        if (requests > 0) summary.Distribution = MetricDistribution.Merge(summary.Distribution,
            counts is null ? null : new(bounds, counts), summary.Requests);
        summary.HasHttpData = true;
        summary.Requests += requests;
        summary.Seconds += seconds;
        bool? error = ServiceHttpMetricsReader.IsError(point.Attributes);
        if (error.HasValue) summary.RequestsWithStatus += requests;
        if (error == true) summary.Errors += requests;
        return true;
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
