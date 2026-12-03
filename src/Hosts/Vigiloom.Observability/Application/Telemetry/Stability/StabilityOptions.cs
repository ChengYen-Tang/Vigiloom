using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

[Flags]
internal enum StabilityThresholds : byte { None = 0, ErrorRate = 1, Latency = 2, Cpu = 4, Memory = 8 }

internal sealed class StabilityOptions
{
    public int BeforeMinutes { get; set; } = 3;
    public int AfterMinutes { get; set; } = 2;
    public int BufferMinutes { get; set; } = 10;
    public int BatchesPerMinute { get; set; } = 32;
    public double? CpuUtilizationThreshold { get; set; }
    public double? MemoryBytesThreshold { get; set; }
    public double? ErrorRateThreshold { get; set; }
    public double? MeanLatencyMillisecondsThreshold { get; set; }
    public int MinimumRequests { get; set; } = 10;

    internal void Validate()
    {
        if (!IsValid()) throw new InvalidOperationException("Invalid Observability stability buffer settings.");
    }

    internal bool IsValid() => BeforeMinutes is >= 0 and <= 30 && AfterMinutes is >= 0 and <= 30 &&
        BufferMinutes >= BeforeMinutes + AfterMinutes + 3 && BufferMinutes <= 120 &&
        BatchesPerMinute is >= 1 and <= 64 && MinimumRequests >= 1 &&
        Valid(CpuUtilizationThreshold, 1) && Valid(MemoryBytesThreshold, double.MaxValue) &&
        Valid(ErrorRateThreshold, 1) && Valid(MeanLatencyMillisecondsThreshold, double.MaxValue);

    internal StabilitySettings ToSettings() => new(BeforeMinutes, AfterMinutes, BufferMinutes, ErrorRateThreshold,
        MeanLatencyMillisecondsThreshold, CpuUtilizationThreshold, MemoryBytesThreshold, MinimumRequests);

    internal StabilityOptions WithSettings(StabilitySettings settings) => new()
    {
        BeforeMinutes = settings.BeforeMinutes, AfterMinutes = settings.AfterMinutes, BufferMinutes = settings.BufferMinutes,
        BatchesPerMinute = BatchesPerMinute, MinimumRequests = settings.MinimumRequests,
        ErrorRateThreshold = settings.ErrorRateThreshold, MeanLatencyMillisecondsThreshold = settings.MeanLatencyMillisecondsThreshold,
        CpuUtilizationThreshold = settings.CpuUtilizationThreshold, MemoryBytesThreshold = settings.MemoryBytesThreshold
    };

    internal StabilityThresholds EnabledThresholds =>
        (ErrorRateThreshold.HasValue ? StabilityThresholds.ErrorRate : 0) |
        (MeanLatencyMillisecondsThreshold.HasValue ? StabilityThresholds.Latency : 0) |
        (CpuUtilizationThreshold.HasValue ? StabilityThresholds.Cpu : 0) |
        (MemoryBytesThreshold.HasValue ? StabilityThresholds.Memory : 0);

    internal (StabilityThresholds Observed, StabilityThresholds Exceeded) Evaluate(long requests, long statuses,
        long errors, double seconds, double? peakCpu, double? peakMemory)
    {
        StabilityThresholds observed = 0, exceeded = 0;
        if (requests >= MinimumRequests)
        {
            if (ErrorRateThreshold is double rate && statuses == requests)
            {
                observed |= StabilityThresholds.ErrorRate;
                if ((double)errors / requests >= rate) exceeded |= StabilityThresholds.ErrorRate;
            }
            if (MeanLatencyMillisecondsThreshold is double latency)
            {
                observed |= StabilityThresholds.Latency;
                if (seconds / requests * 1000 >= latency) exceeded |= StabilityThresholds.Latency;
            }
        }
        if (CpuUtilizationThreshold is double cpu && peakCpu is double usage)
        {
            observed |= StabilityThresholds.Cpu;
            if (usage >= cpu) exceeded |= StabilityThresholds.Cpu;
        }
        if (MemoryBytesThreshold is double memory && peakMemory is double bytes)
        {
            observed |= StabilityThresholds.Memory;
            if (bytes >= memory) exceeded |= StabilityThresholds.Memory;
        }
        return (observed, exceeded);
    }

    private static bool Valid(double? value, double maximum) =>
        value is null || double.IsFinite(value.Value) && value.Value > 0 && value.Value <= maximum;
}
