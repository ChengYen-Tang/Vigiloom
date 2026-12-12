namespace Vigiloom.Observability.Domain.Telemetry;

internal sealed class StabilityMetric
{
    public long RowId { get; private set; }
    public Guid ServiceId { get; init; }
    public Guid? InstanceId { get; init; }
    public DateTimeOffset Start { get; init; }
    public bool Daily { get; init; }
    public bool HasHttpData { get; set; }
    public long Requests { get; set; }
    public long Errors { get; set; }
    public long RequestsWithStatus { get; set; }
    public double Seconds { get; set; }
    public bool Incomplete { get; set; }
    public bool Abnormal { get; set; }
    public double? PeakCpu { get; set; }
    public double? PeakMemory { get; set; }
    public string? Distribution { get; set; }
}

internal sealed class StabilityServiceState
{
    public Guid ServiceId { get; init; }
    public DateTimeOffset EvaluatedAt { get; set; }
    public DateTimeOffset? FirstHttpMinute { get; set; }
    public byte Causes { get; set; }
    public string? InstanceCausesJson { get; set; }
    public long Generation { get; set; }
}

internal sealed class StabilityMetricCursor
{
    public long RowId { get; private set; }
    public Guid ServiceId { get; init; }
    public Guid? InstanceId { get; init; }
    public byte[] SeriesHash { get; init; } = [];
    public DateTimeOffset LastAt { get; set; }
    public byte[] Point { get; set; } = [];
    public byte[]? DeltaIntervals { get; set; }
}
