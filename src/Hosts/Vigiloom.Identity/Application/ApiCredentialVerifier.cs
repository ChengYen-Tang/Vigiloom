using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Identity.Persistence;
using Vigiloom.Identity.Domain;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Identity.Application;

/// <summary>Validates an API credential against the current identity data.</summary>
public sealed class ApiCredentialVerifier(IdentityAccessDbContext db)
{
    // Old API-only nodes verify a bare 32-byte secret. Bind MCP secrets to their purpose even during rolling upgrades.
    internal static byte[] Digest(ReadOnlySpan<byte> secret, TokenUse uses)
    {
        if (uses == TokenUse.Api) return SHA256.HashData(secret);
        Span<byte> scoped = stackalloc byte[36];
        "MCP:"u8.CopyTo(scoped);
        secret.CopyTo(scoped[4..]);
        try { return SHA256.HashData(scoped); }
        finally { CryptographicOperations.ZeroMemory(scoped); }
    }

    // Re-evaluate the owner and current role on every request, including export redemption.
    private IQueryable<ActiveToken> Active(TokenUse use)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return from credential in db.ApiCredentials.AsNoTracking()
               join owner in db.Users on credential.CreatedBy equals owner.Id
               join membership in db.UserRoles on owner.Id equals membership.UserId
               join role in db.Roles on membership.RoleId equals role.Id
               where credential.RevokedAt == null && (credential.ExpiresAt == null || credential.ExpiresAt > now)
                     && (credential.Uses & use) == use
                     && (!owner.LockoutEnabled || owner.LockoutEnd == null || owner.LockoutEnd <= now)
                     && (role.Name == BuiltInRoles.Administrator || role.Name == BuiltInRoles.ReadOnly)
               select new ActiveToken
               {
                   Id = credential.Id, McpActorId = credential.McpActorId, Name = credential.Name,
                   Verifier = credential.Verifier, Uses = credential.Uses,
                   CanWrite = credential.CanWrite && role.Name == BuiltInRoles.Administrator
               };
    }

    private sealed class ActiveToken
    {
        public Guid Id { get; init; }
        public Guid? McpActorId { get; init; }
        public required string Name { get; init; }
        public required byte[] Verifier { get; init; }
        public TokenUse Uses { get; init; }
        public bool CanWrite { get; init; }
    }

    internal Task<bool> IsMcpActorActiveAsync(Guid actorId, CancellationToken token) =>
        Active(TokenUse.Mcp).AnyAsync(x => x.McpActorId == actorId, token);

    public async Task<VerifiedApiCredential?> VerifyAsync(string value, CancellationToken token = default, bool isMcp = false)
    {
        if (value.Length != 80 || value[36] != '.' || !Guid.TryParseExact(value[..36], "D", out Guid id)) return null;
        byte[] secret;
        try { secret = WebEncoders.Base64UrlDecode(value[37..]); }
        catch (FormatException) { return null; }
        try
        {
            if (secret.Length != 32) return null;
            ActiveToken? credential = await Active(isMcp ? TokenUse.Mcp : TokenUse.Api)
                .Where(x => x.Id == id).OrderByDescending(x => x.CanWrite).FirstOrDefaultAsync(token);
            if (credential is null || !CryptographicOperations.FixedTimeEquals(credential.Verifier, Digest(secret, credential.Uses)))
                return null;
            Guid? actor = isMcp ? credential.McpActorId : credential.Id;
            return actor is Guid actorId ? new(actorId, credential.Name, credential.CanWrite) : null;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}

public sealed record VerifiedApiCredential(Guid Id, string Name, bool CanWrite);
