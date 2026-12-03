using System.Text.Json;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed record MetricDistribution(double[] Bounds, long[] Counts)
{
    internal static string? Merge(string? existing, MetricDistribution? next, long previousRequests)
    {
        if (next is null) return null;
        if (previousRequests == 0) return JsonSerializer.Serialize(next);
        if (existing is null) return null;
        MetricDistribution? current = JsonSerializer.Deserialize<MetricDistribution>(existing);
        if (current is null || !current.Bounds.AsSpan().SequenceEqual(next.Bounds) ||
            current.Counts.Length != next.Counts.Length) return null;
        for (int index = 0; index < next.Counts.Length; index++)
            current.Counts[index] = checked(current.Counts[index] + next.Counts[index]);
        return JsonSerializer.Serialize(current);
    }

    internal double? Percentile(long requests, double percentile)
    {
        if (requests == 0) return null;
        double rank = Math.Ceiling(requests * percentile);
        long count = 0;
        for (int index = 0; index < Bounds.Length; index++)
        {
            count += Counts[index];
            if (count >= rank) return Bounds[index] * 1000;
        }
        return null;
    }
}
