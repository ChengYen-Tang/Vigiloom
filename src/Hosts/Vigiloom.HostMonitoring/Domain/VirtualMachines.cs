namespace Vigiloom.HostMonitoring.Domain;

public sealed class VmInventory
{
    public Guid AgentId { get; init; }
    public DateTimeOffset At { get; set; }
    public byte[]? Snapshot { get; set; }
}

public sealed class VmSample
{
    public long RowId { get; init; }
    public Guid AgentId { get; init; }
    public Guid VmId { get; init; }
    public DateTimeOffset At { get; init; }
    public double? CpuPercent { get; init; }
    public long? MemoryBytes { get; init; }
    public double? ReceiveBytesPerSecond { get; init; }
    public double? SendBytesPerSecond { get; init; }
}
