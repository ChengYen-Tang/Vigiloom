using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Transport;

/// <summary>Creates immutable bounded wire batches from an ordered metric collection.</summary>
public static class MetricBatchBuilder
{
    // A point can contain up to 384 UTF-16 characters of source and dimension.
    // JSON escaping can take six bytes per character; 250 leaves room for the
    // envelope and the remaining fields within the one-MiB protocol limit.
    public const int MaximumPointsPerBatch = 250;

    public static IReadOnlyList<QueuedBatch> Create(IReadOnlyList<AgentMetricPoint> points, DateTimeOffset enqueuedAt)
    {
        ArgumentNullException.ThrowIfNull(points);
        List<QueuedBatch> batches = new((points.Count + MaximumPointsPerBatch - 1) / MaximumPointsPerBatch);
        for (int offset = 0; offset < points.Count; offset += MaximumPointsPerBatch)
        {
            int count = Math.Min(MaximumPointsPerBatch, points.Count - offset);
            AgentMetricPoint[]? items = new AgentMetricPoint[count];
            for (int i = 0; i < count; i++) items[i] = points[offset + i];
            AgentMetricBatch batch = new(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), enqueuedAt, items);
            byte[] payload = AgentMetricBatchCodec.Serialize(batch);
            batches.Add(new(batch.BatchId, batch.EnqueuedAt, count, payload));
        }
        return batches;
    }
}
