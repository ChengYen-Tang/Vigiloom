using Vigiloom.Contracts.Services;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Issues and validates dedicated application-source credentials. Callers authorize issuance and revocation.</summary>
public sealed class SourceCredentials(IDbContextFactory<ServiceObservabilityDbContext> contexts, TimeProvider clock)
{
    private const string Prefix = "vls_";
    private const int SecretLength = 32;

    internal async Task<SourceCredentialIssue> IssueAsync(string name, CancellationToken token)
    {
        (ServiceSource source, string credential) = Create(name, clock.GetUtcNow());
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        db.Sources.Add(source);
        await db.SaveChangesAsync(token);
        return new(source.Id, credential);
    }

    internal static (ServiceSource Source, string Credential) Create(string name, DateTimeOffset now)
    {
        byte[] secret = RandomNumberGenerator.GetBytes(SecretLength);
        try
        {
            ServiceSource source = new(name, SHA256.HashData(secret), now);
            return (source, $"{Prefix}{source.Id:D}.{Base64Url(secret)}");
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static (byte[] Verifier, string Credential) CreateFor(Guid sourceId)
    {
        byte[] secret = RandomNumberGenerator.GetBytes(SecretLength);
        try { return (SHA256.HashData(secret), $"{Prefix}{sourceId:D}.{Base64Url(secret)}"); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <summary>Returns the source identity only; write transactions must independently revalidate revocation.</summary>
    internal async Task<Guid?> AuthenticateAsync(string? credential, CancellationToken token) =>
        (await AuthenticateVersionedAsync(credential, token))?.SourceId;

    /// <summary>Reads verifier and version together so rotation cannot issue an old credential a new version.</summary>
    public async Task<AuthenticatedSource?> AuthenticateVersionedAsync(string? credential, CancellationToken token)
    {
        if (!TryParse(credential, out Guid sourceId, out byte[]? secret)) return null;
        try
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            var source = await db.Sources.AsNoTracking().Where(x => x.Id == sourceId && x.RevokedAt == null)
                .Select(x => new { x.Id, x.Verifier, x.Version }).SingleOrDefaultAsync(token);
            if (source is null) return null;
            byte[] verifier = SHA256.HashData(secret);
            return CryptographicOperations.FixedTimeEquals(verifier, source.Verifier) ? new(source.Id, source.Version) : null;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal async Task<bool> RevokeAsync(Guid sourceId, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        ServiceSource? source = await db.Sources.SingleOrDefaultAsync(x => x.Id == sourceId, token);
        if (source is null) return false;
        source.Revoke(clock.GetUtcNow());
        await db.SaveChangesAsync(token);
        return true;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryParse(string? value, out Guid sourceId, out byte[] secret)
    {
        sourceId = default;
        secret = [];
        // 4-character prefix, canonical GUID, separator, and unpadded 32-byte Base64URL.
        if (value is not { Length: 84 } || !value.StartsWith(Prefix, StringComparison.Ordinal) || value[40] != '.' ||
            !Guid.TryParseExact(value.AsSpan(4, 36), "D", out sourceId) || sourceId.Version != 7) return false;
        ReadOnlySpan<char> encoded = value.AsSpan(41);
        foreach (char c in encoded)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return false;
        try
        {
            secret = Convert.FromBase64String(encoded.ToString().Replace('-', '+').Replace('_', '/') + "=");
            if (secret.Length == SecretLength && string.Equals(Base64Url(secret), encoded.ToString(), StringComparison.Ordinal)) return true;
            CryptographicOperations.ZeroMemory(secret);
            secret = [];
            return false;
        }
        catch (FormatException) { return false; }
    }
}

/// <summary>A source identity and its authenticated database version; the version is not a credential.</summary>
public sealed record AuthenticatedSource(Guid SourceId, byte[] Version);
