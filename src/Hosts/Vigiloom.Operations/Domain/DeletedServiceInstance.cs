namespace Vigiloom.Operations.Domain;

/// <summary>Prevents delayed reports from re-creating a deleted instance's history.</summary>
internal sealed class DeletedServiceInstance
{
    public Guid InstanceId { get; set; }
}
