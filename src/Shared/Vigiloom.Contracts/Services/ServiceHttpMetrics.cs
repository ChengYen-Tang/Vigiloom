namespace Vigiloom.Contracts.Services;

/// <summary>HTTP metrics derived from received histograms. The observation range spans all included instances, whose individual periods may differ; it does not guarantee complete traffic.</summary>
public sealed record ServiceHttpMetrics(string State, DateTimeOffset? ObservedFrom, DateTimeOffset? ObservedTo,
    long? RequestCount, double? MeanDurationMilliseconds, double? ErrorRatio)
{
    public string? Resolution { get; init; }
    public bool Incomplete { get; init; }
    public bool Abnormal { get; init; }
    public double? P95Milliseconds { get; init; }
    public double? P99Milliseconds { get; init; }
    public double? PeakCpuUtilization { get; init; }
    public double? PeakMemoryBytes { get; init; }
    public IReadOnlyList<ServiceStabilityBucket> Buckets { get; init; } = [];
    public IReadOnlyList<ServiceStabilityBucket> IncidentMinutes { get; init; } = [];
    public bool IncidentMinutesTruncated { get; init; }
}

public sealed record ServiceStabilityBucket(DateTimeOffset Start, bool Daily, long? Requests, long? Errors,
    double? MeanMilliseconds, bool Abnormal, bool Incomplete)
{
    public double? P95Milliseconds { get; init; }
}
