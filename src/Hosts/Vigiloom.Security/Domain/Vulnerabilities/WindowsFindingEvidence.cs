namespace Vigiloom.Security.Domain.Vulnerabilities;

public sealed class WindowsFindingEvidence
{
    public long RowId { get; private set; }
    public required string Content { get; init; }
}
