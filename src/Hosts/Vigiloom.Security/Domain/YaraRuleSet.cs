namespace Vigiloom.Security.Domain;

public sealed class YaraRuleSet
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public long RowId { get; private set; }
    public required string Name { get; set; }
    public required string Rules { get; set; }
    public string? Source { get; set; }
    public Guid UpdatedBy { get; set; }
    public byte[] Version { get; private set; } = [];
}
