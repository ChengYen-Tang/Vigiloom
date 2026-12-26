using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

internal interface IPublicLatencyReader
{
    Task<PublicLatencyBucket[]?> LatencyAsync(Guid[] ids, DateTimeOffset from, DateTimeOffset to, CancellationToken token);
}

internal static class GroupLatency
{
    public static async Task<PublicDeviceHistory> ReadAsync(IPublicStatusClient published, PublicDevice[] visible,
        int hours, TimeProvider clock, CancellationToken token)
    {
        TimeSpan step = TimeSpan.FromMinutes(5);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset end = now.AddTicks(-(now.UtcTicks % step.Ticks));
        DateTimeOffset start = end.AddHours(-hours);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        int buckets = (int)((end - start).Ticks / step.Ticks);
        double[] totals = new double[buckets];
        int[] counts = new int[buckets];
        void Add(DateTimeOffset from, double total, int count)
        {
            if (from < start || from >= end) return;
            int index = (int)((from - start).Ticks / step.Ticks);
            totals[index] += total;
            counts[index] += count;
        }

        foreach (Guid[] ids in visible.Where(device => device.HasPublicHistory).Select(device => device.Id).Chunk(50))
        {
            PublicLatencyBucket[]? points = published is IPublicLatencyReader reader
                ? await reader.LatencyAsync(ids, start, end, timeout.Token) : null;
            if (points is not null)
            {
                foreach (PublicLatencyBucket point in points) Add(point.From, point.Total, point.Count);
                continue;
            }

            // During rolling upgrades older Network replicas only serve individual histories.
            foreach (Guid[] batch in ids.Chunk(PublicHistoryAdmission.Capacity))
            {
                PublicDeviceHistory?[] histories = await Task.WhenAll(batch.Select(id => published.DeviceHistoryAsync(id, start, end, timeout.Token)));
                foreach (PublicDeviceHistory? history in histories)
                    foreach (PublicDeviceHistoryPoint point in history?.Points ?? [])
                        if (point.AverageLatencyMilliseconds is double latency) Add(point.From, latency, 1);
            }
        }
        if (!counts.Any(count => count > 0)) return new([], now);
        return new(Enumerable.Range(0, counts.Length).Select(i => new PublicDeviceHistoryPoint(start.AddTicks(step.Ticks * i),
            counts[i] == 0 ? null : totals[i] / counts[i])).ToArray(), now);
    }
}
