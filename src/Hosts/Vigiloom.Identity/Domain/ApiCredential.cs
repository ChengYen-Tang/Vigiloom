using Vigiloom.BuildingBlocks.Identifiers;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Identity.Domain;

/// <summary>A personal access token owned by its issuing account. The secret itself is never persisted.</summary>
public sealed class ApiCredential
{
    private ApiCredential() { }

    public ApiCredential(string name, byte[] verifier, bool canWrite, DateTimeOffset? expiresAt, Guid createdBy, TokenUse uses = TokenUse.Api)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128 || verifier.Length != 32 || createdBy == Guid.Empty)
            throw new ArgumentException("Invalid API credential fields.");
        Id = ResourceIds.Create();
        Name = name;
        Verifier = verifier;
        CanWrite = canWrite;
        if (uses is not (TokenUse.Api or TokenUse.Mcp or TokenUse.Both))
            throw new ArgumentOutOfRangeException(nameof(uses));
        Uses = uses;
        // The audit feed distinguishes both transports even when the secret is shared.
        McpActorId = uses.HasFlag(TokenUse.Mcp) ? ResourceIds.Create() : null;
        ExpiresAt = expiresAt?.ToUniversalTime();
        CreatedBy = createdBy;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public long RowId { get; private set; }
    public string Name { get; private set; } = null!;
    public byte[] Verifier { get; private set; } = [];
    public bool CanWrite { get; private set; }
    public TokenUse Uses { get; private set; }
    public Guid? McpActorId { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public byte[] Version { get; private set; } = [];

    public void Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null) return;
        RevokedAt = UpdatedAt = now.ToUniversalTime();
    }
}
