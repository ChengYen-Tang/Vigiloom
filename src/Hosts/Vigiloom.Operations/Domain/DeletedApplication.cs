namespace Vigiloom.Operations.Domain;

// Blocks late telemetry after permanent deletion without retaining application data.
internal sealed class DeletedApplication
{
    public Guid ServiceId { get; set; }
}
