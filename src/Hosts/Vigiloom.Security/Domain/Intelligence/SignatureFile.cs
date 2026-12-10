namespace Vigiloom.Security.Domain.Intelligence;

/// <summary>Original source material retained without asserting rule support or license eligibility.</summary>
public sealed class SignatureFile
{
    internal const int MaximumBytes = 1024 * 1024;
    internal const int MaximumYaraBytes = 2 * 1024 * 1024;

    public long RowId { get; private set; }
    public Guid RevisionId { get; set; }
    public required string Path { get; set; }
    public int Kind { get; set; }
    public required byte[] Digest { get; set; }
    public required byte[] Content { get; set; }
    internal byte[]? ContentFingerprint { get; private set; }
}
