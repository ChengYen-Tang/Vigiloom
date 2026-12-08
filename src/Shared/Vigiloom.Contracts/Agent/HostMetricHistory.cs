namespace Vigiloom.Contracts.Agent;

/// <summary>A single available host measurement; absent measurements are not represented as zero.</summary>
public sealed record HostMetricValue(DateTimeOffset OccurredAt, DateTimeOffset ReceivedAt, AgentMetricKind Kind,
    string Source, string? Dimension, double Value)
{
    /// <summary>The registration that produced this measurement. Registrations must not be combined into one series.</summary>
    public Guid AgentId { get; init; }
}

/// <summary>One bounded page of host measurements; the continuation token is opaque.</summary>
public sealed record HostMetricPage(IReadOnlyList<HostMetricValue> Items, string? NextCursor);

/// <summary>A distinct metric source from one Agent registration.</summary>
public sealed record HostMetricSeries(Guid AgentId, string Source, string? Dimension);

/// <summary>A page of metric sources available in the requested history.</summary>
public sealed record HostMetricSeriesPage(IReadOnlyList<HostMetricSeries> Items, bool HasMore)
{
    public int RawRetentionDays { get; init; } = HostMetricRetention.Hours / 24;
    public int RollupRetentionDays { get; init; } = HostMetricRetention.Hours / 24;
}

/// <summary>A populated UTC time bucket for a single Agent and metric series.</summary>
public sealed record HostMetricBucket(DateTimeOffset Start, DateTimeOffset LastObservedAt,
    double Minimum, double Maximum, double Average, long Samples);

/// <summary>Only populated buckets are returned; absence never means zero.</summary>
public sealed record HostMetricAggregate(Guid AgentId, string Source, string? Dimension,
    int BucketSeconds, IReadOnlyList<HostMetricBucket> Buckets)
{
    /// <summary>At least one clipped time bucket could not be reconstructed from retained raw data.</summary>
    public bool HasIncompleteBuckets { get; init; }
}
