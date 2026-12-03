namespace Vigiloom.Observability.Domain.Telemetry;

internal sealed class IncidentEvidence
{
    public long RowId { get; private set; }
    public Guid ServiceId { get; init; }
    public Guid? InstanceId { get; init; }
    public DateTimeOffset Minute { get; init; }
    public byte Signal { get; init; }
    public byte[] Payload { get; init; } = [];
}
