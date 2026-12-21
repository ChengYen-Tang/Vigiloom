using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Validates reporting keys for health reports and discovery observations only.</summary>
public sealed class ReportCredentials(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const string Prefix = "vls_";
    private const int SecretLength = 32;

    internal static (byte[] Verifier, string Credential) CreateFor(Guid keyId)
    {
        byte[] secret = RandomNumberGenerator.GetBytes(SecretLength);
        try { return (SHA256.HashData(secret), $"{Prefix}{keyId:D}.{Base64Url(secret)}"); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // Rotation always creates a new ID. The write transaction checks it against the target's service.
    internal async Task<Guid?> AuthenticateAsync(string? credential, CancellationToken token)
    {
        if (!TryParse(credential, out Guid keyId, out byte[] secret)) return null;
        try
        {
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
            byte[]? verifier = await db.Services.AsNoTracking()
                .Where(x => x.ReportKeyId == keyId && !x.IsSelf && x.RevokedAt == null && x.ArchivedAt == null)
                .Select(x => x.ReportVerifier).FirstOrDefaultAsync(token);
            return verifier is { Length: 32 } && CryptographicOperations.FixedTimeEquals(SHA256.HashData(secret), verifier)
                ? keyId : null;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryParse(string? value, out Guid keyId, out byte[] secret)
    {
        keyId = default;
        secret = [];
        // 4-character prefix, canonical GUID, separator, and unpadded 32-byte Base64URL.
        if (value is not { Length: 84 } || !value.StartsWith(Prefix, StringComparison.Ordinal) || value[40] != '.' ||
            !Guid.TryParseExact(value.AsSpan(4, 36), "D", out keyId) || keyId.Version != 7) return false;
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
