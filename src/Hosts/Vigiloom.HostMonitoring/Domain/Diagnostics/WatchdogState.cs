namespace Vigiloom.HostMonitoring.Domain.Diagnostics;

internal sealed class WatchdogState
{
    public Guid AgentId { get; init; }
    public Guid DeviceId { get; init; }
    public long RowId { get; private set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public required string Version { get; set; }
    public required string SampleJson { get; set; }
    public Guid? CommandId { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }
    public bool Restart { get; set; }
    public bool? Succeeded { get; set; }
}
