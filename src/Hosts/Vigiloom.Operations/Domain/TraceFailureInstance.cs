namespace Vigiloom.Operations.Domain;

/// <summary>One instance that reported an error for a trace in the service timeline.</summary>
internal sealed class TraceFailureInstance
{
    public long TimelineRowId { get; set; }
    public Guid InstanceId { get; set; }
}
