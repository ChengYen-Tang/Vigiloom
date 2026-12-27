namespace Vigiloom.HostMonitoring.Domain;

public sealed class VmInventory
{
    public Guid AgentId { get; init; }
    public DateTimeOffset At { get; set; }
    public byte[]? Snapshot { get; set; }
}
