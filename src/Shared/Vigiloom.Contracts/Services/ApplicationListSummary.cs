namespace Vigiloom.Contracts.Services;

public sealed record ApplicationListSummary(PublicHealthOverview Health, int ActiveInstances, int? HealthyInstances,
    double? ErrorRatio, double? P95Milliseconds, bool MetricsIncomplete = false);
