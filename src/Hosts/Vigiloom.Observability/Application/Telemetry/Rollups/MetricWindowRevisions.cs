using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

internal enum WindowRevisionResult { Updated, RawPruned, CapacityExceeded }

/// <summary>Marks windows changed by a raw metric transaction. The caller holds every affected service lock.</summary>
internal static class MetricWindowRevisions
{
    private const int QueryChunk = 1000;

    internal static bool Add(Dictionary<Guid, HashSet<DateTimeOffset>> changes, Guid serviceId, MetricIngestion.MetricGroup data)
    {
        bool delta = data.Metadata.DataCase switch
        {
            Metric.DataOneofCase.Sum => data.Metadata.Sum.AggregationTemporality == AggregationTemporality.Delta,
            Metric.DataOneofCase.Histogram => data.Metadata.Histogram.AggregationTemporality == AggregationTemporality.Delta,
            Metric.DataOneofCase.ExponentialHistogram => data.Metadata.ExponentialHistogram.AggregationTemporality == AggregationTemporality.Delta,
            _ => false
        };
        if (!changes.TryGetValue(serviceId, out HashSet<DateTimeOffset>? windows)) changes.Add(serviceId, windows = []);
        foreach (MetricIngestion.MetricValue? point in data.Points)
        {
            if (!(delta ? MetricWindow.TryForDeltaEnd(point.Time, out MetricWindow window) : MetricWindow.TryForSample(point.Time, out window)))
                return false;
            windows.Add(DateTimeOffset.UnixEpoch.AddTicks(checked((long)(window.Start / 100))));
        }
        return true;
    }

    internal static async Task<WindowRevisionResult> MarkAsync(ServiceObservabilityDbContext db,
        IReadOnlyDictionary<Guid, HashSet<DateTimeOffset>> changes, CancellationToken token)
    {
        foreach ((Guid serviceId, HashSet<DateTimeOffset> windows) in changes.OrderBy(pair => pair.Key))
        {
            DateTimeOffset? retainedAfter = await db.Services.AsNoTracking().Where(x => x.Id == serviceId).Select(x => x.MetricRetainedAfter).SingleAsync(token);
            if (retainedAfter is { } cutoff && windows.Any(start => start < cutoff)) return WindowRevisionResult.RawPruned;
            Dictionary<DateTimeOffset, MetricRollupWindow> existing = new();
            foreach (DateTimeOffset[]? chunk in windows.Chunk(QueryChunk))
            {
                List<MetricRollupWindow> records = await db.MetricRollupWindows.Where(x => x.ServiceId == serviceId && chunk.Contains(x.WindowStart)).ToListAsync(token);
                foreach (MetricRollupWindow? record in records) existing.Add(record.WindowStart, record);
            }
            if (existing.Values.Any(x => x.RawPruned)) return WindowRevisionResult.RawPruned;
            if (existing.Values.Any(x => x.InputRevision == long.MaxValue)) return WindowRevisionResult.CapacityExceeded;
            foreach (DateTimeOffset start in windows)
            {
                if (existing.TryGetValue(start, out MetricRollupWindow? window)) window.InputRevision++;
                else db.MetricRollupWindows.Add(new MetricRollupWindow { ServiceId = serviceId, WindowStart = start, InputRevision = 1 });
            }
        }
        return WindowRevisionResult.Updated;
    }
}
