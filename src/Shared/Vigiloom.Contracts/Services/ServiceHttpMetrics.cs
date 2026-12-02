namespace Vigiloom.Contracts.Services;

/// <summary>HTTP metrics derived from received histograms. The observation range spans all included instances, whose individual periods may differ; it does not guarantee complete traffic.</summary>
public sealed record ServiceHttpMetrics(string State, DateTimeOffset? ObservedFrom, DateTimeOffset? ObservedTo,
    long? RequestCount, double? MeanDurationMilliseconds, double? ErrorRatio);
