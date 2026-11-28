namespace Vigiloom.Operations.Domain.Logs;

/// <summary>Protects a host log while a specific security delivery is unfinished.</summary>
public sealed class HostLogSecurityReference
{
    public Guid DeliveryId { get; set; }
    public Guid AgentId { get; set; }
    public Guid MessageId { get; set; }
}
