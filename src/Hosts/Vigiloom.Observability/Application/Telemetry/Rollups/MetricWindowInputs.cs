using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

/// <summary>Reads bounded candidates for one service and one five-minute window.</summary>
internal static class MetricWindowInputs
{
    internal const int MaximumPoints = 10_000;
    internal const long MaximumBytes = 16 * 1024 * 1024;
    internal sealed record Result(IReadOnlyList<MetricPoint> Points, bool CapacityExceeded);

    /// <remarks>The caller must authorize the service and coordinate concurrent writes and cleanup.
    /// The inclusive SQL upper bound deliberately includes boundary candidates. The caller must
    /// classify each original nanosecond endpoint using its metric type and temporality.</remarks>
    internal static async Task<Result> ReadAsync(ServiceObservabilityDbContext db, Guid serviceId, MetricWindow window,
        CancellationToken token, int maxPoints = MaximumPoints, long maxBytes = MaximumBytes, byte[]? metricName = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (serviceId.Version != 7 || window.Start % MetricWindow.WidthNanoseconds != 0 ||
            window.End <= window.Start || window.End - window.Start != MetricWindow.WidthNanoseconds ||
            maxPoints is < 1 or > MaximumPoints || maxBytes is < 1 or > MaximumBytes)
            throw new ArgumentException("A service, aligned five-minute window and bounded limits are required.");
        DateTimeOffset from = DateTimeOffset.UnixEpoch.AddTicks(checked((long)(window.Start / 100)));
        DateTimeOffset through = DateTimeOffset.UnixEpoch.AddTicks(checked((long)(window.End / 100)));
        List<MetricPoint> points = new(Math.Min(maxPoints, 256));
        long bytes = 0;
        IQueryable<MetricPoint>? candidates = db.MetricPoints.AsNoTrackingWithIdentityResolution().Include(point => point.Context)
            .Where(point => point.ServiceId == serviceId && point.OccurredAt >= from && point.OccurredAt <= through);
        // Old contexts may predate the name index and must still be inspected.
        if (metricName is not null)
            candidates = candidates.Where(point => point.Context.MetricNameBytes == metricName || point.Context.MetricNameBytes == null);
        IQueryable<MetricPoint> query = candidates.OrderBy(point => point.OccurredAt).ThenBy(point => point.RowId).Take(maxPoints + 1);
        await foreach (MetricPoint? point in query.AsAsyncEnumerable().WithCancellation(token))
        {
            // Charge repeated context to each point; this is conservative when EF shares an instance.
            long size = (long)point.PointPayload.Length + point.Context.ResourcePayload.Length +
                point.Context.ScopePayload.Length + point.Context.MetricPayload.Length +
                2L * (point.Context.ResourceSchemaUrl.Length + point.Context.ScopeSchemaUrl.Length);
            if (points.Count == maxPoints || size > maxBytes - bytes) return new([], true);
            points.Add(point);
            bytes += size;
        }
        return new(points, false);
    }
}
