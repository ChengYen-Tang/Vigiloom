namespace Vigiloom.Contracts.Services;

public sealed record StabilitySettings(int BeforeMinutes, int AfterMinutes, int BufferMinutes,
    double? ErrorRateThreshold, double? MeanLatencyMillisecondsThreshold, double? CpuUtilizationThreshold,
    double? MemoryBytesThreshold, int MinimumRequests);

public sealed record StabilitySettingsView(StabilitySettings Settings, string Version);
