using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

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
        foreach (PublicDevice[] batch in visible.Where(device => device.HasPublicHistory).Chunk(PublicHistoryAdmission.Capacity))
        {
            PublicDeviceHistory?[] histories = await Task.WhenAll(batch.Select(device => published.DeviceHistoryAsync(device.Id, start, end, timeout.Token)));
            foreach (PublicDeviceHistory? history in histories)
            {
                foreach (PublicDeviceHistoryPoint point in history?.Points ?? [])
                {
                    if (point.From < start || point.From >= end || point.AverageLatencyMilliseconds is not double latency) continue;
                    int index = (int)((point.From - start).Ticks / step.Ticks);
                    totals[index] += latency;
                    counts[index]++;
                }
            }
        }
        if (!counts.Any(count => count > 0)) return new([], now);
        return new(Enumerable.Range(0, counts.Length).Select(i => new PublicDeviceHistoryPoint(start.AddTicks(step.Ticks * i),
            counts[i] == 0 ? null : totals[i] / counts[i])).ToArray(), now);
    }
}
