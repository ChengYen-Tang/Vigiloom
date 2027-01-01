using Vigiloom.Contracts.Devices;

namespace Vigiloom.HostMonitoring.Domain;

// Current state belongs to the device. No Agent registration and no history of guest snapshots.
internal sealed class EsxiState
{
    public Guid DeviceId { get; init; }
    public Guid? Lease { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public DateTimeOffset? MachinesAt { get; set; }
    public EsxiStatus Status { get; set; }
    public byte[]? Inventory { get; set; }
    public byte[]? Machines { get; set; }
    public byte[]? Diagnostics { get; set; }
    public byte[]? Runtime { get; set; }
}

internal sealed class EsxiReading
{
    public long RowId { get; private set; }
    public Guid DeviceId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public double? CpuPercent { get; init; }
    public long? MemoryUsedBytes { get; init; }
    public byte[]? Traffic { get; init; }
}
