using System.Security.Claims;
using System.Security.Cryptography;
using Vigiloom.Contracts.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application;

public sealed class ApiCredentials(IdentityAccessDbContext db, UserManager<Account> users,
    IOptions<IdentityOptions> options)
{
    public async Task<ApiCredentialPage> ListAsync(ClaimsPrincipal actor, int page = 1, CancellationToken token = default,
        CredentialFilter filter = CredentialFilter.All, Guid? selectedId = null, bool allOwners = false)
    {
        (Account account, bool administrator) = await RequireOwnerAsync(actor);
        const int pageSize = 50;
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, int.MaxValue / pageSize);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IQueryable<ApiCredential> all = db.ApiCredentials.AsNoTracking();
        if (!allOwners || !administrator) all = all.Where(x => x.CreatedBy == account.Id);
        IQueryable<ApiCredential> query = filter switch
        {
            CredentialFilter.Active => all.Where(x => x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now)),
            CredentialFilter.Expired => all.Where(x => x.RevokedAt == null && x.ExpiresAt <= now),
            CredentialFilter.Revoked => all.Where(x => x.RevokedAt != null),
            CredentialFilter.All => all,
            _ => throw new ArgumentOutOfRangeException(nameof(filter))
        };
        int count = await query.CountAsync(token);
        page = Math.Min(page, Math.Max(0, count - 1) / pageSize + 1);
        ApiCredentialSummary[] credentials = await Summaries(query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)).ToArrayAsync(token);
        ApiCredentialSummary? selected = selectedId is Guid id
            ? credentials.FirstOrDefault(x => x.Id == id) ?? await Summaries(all.Where(x => x.Id == id)).SingleOrDefaultAsync(token)
            : null;
        return new(credentials, count, page, pageSize, now, selected);
    }

    private IQueryable<ApiCredentialSummary> Summaries(IQueryable<ApiCredential> query) =>
        query.Select(x => new ApiCredentialSummary(x.Id, x.Name, x.CanWrite, x.CreatedAt, x.ExpiresAt, x.RevokedAt, x.Uses, x.CreatedBy,
            db.Users.Where(user => user.Id == x.CreatedBy).Select(user => user.UserName).FirstOrDefault()));

    public async Task<ApiCredentialIssueResult> IssueAsync(ClaimsPrincipal actor, string name, bool canWrite, int days,
        string password, CancellationToken token = default, TokenUse uses = TokenUse.Api)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || days is < 0 or > 365 ||
            uses is not (TokenUse.Api or TokenUse.Mcp or TokenUse.Both))
            return new(ApiCredentialStatus.InvalidInput, null);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, token);
        (Account account, bool administrator) = await RequireOwnerAsync(actor);
        if (canWrite && !administrator) return new(ApiCredentialStatus.InvalidInput, null);
        if (!await users.CheckPasswordAsync(account, password)) return new(ApiCredentialStatus.InvalidPassword, null);
        byte[] secretBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            ApiCredential credential = new(name.Trim(), ApiCredentialVerifier.Digest(secretBytes, uses), canWrite,
                days == 0 ? null : DateTimeOffset.UtcNow.AddDays(days), account.Id, uses);
            db.ApiCredentials.Add(credential);
            db.ApiCredentialAuditEvents.Add(new ApiCredentialAuditEvent(account.Id, credential.Id, "ApiCredentialIssued", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return new(ApiCredentialStatus.Success, $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(secretBytes)}");
        }
        finally { CryptographicOperations.ZeroMemory(secretBytes); }
    }

    public async Task<ApiCredentialStatus> RevokeAsync(ClaimsPrincipal actor, Guid id, string password, CancellationToken token = default)
    {
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, token);
        (Account account, bool administrator) = await RequireOwnerAsync(actor);
        if (!await users.CheckPasswordAsync(account, password)) return ApiCredentialStatus.InvalidPassword;
        ApiCredential? credential = await db.ApiCredentials.SingleOrDefaultAsync(x => x.Id == id, token);
        if (credential is null || (!administrator && credential.CreatedBy != account.Id)) return ApiCredentialStatus.NotFound;
        if (credential.RevokedAt is null)
        {
            credential.Revoke(DateTimeOffset.UtcNow);
            db.ApiCredentialAuditEvents.Add(new ApiCredentialAuditEvent(account.Id, id, "ApiCredentialRevoked", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(token);
        return ApiCredentialStatus.Success;
    }

    private async Task<(Account Owner, bool Administrator)> RequireOwnerAsync(ClaimsPrincipal principal)
    {
        Account account = await CurrentAccount.FindValidAsync(db, users, principal, options)
            ?? throw new UnauthorizedAccessException();
        IList<string> roles = await users.GetRolesAsync(account);
        bool administrator = roles.Contains(BuiltInRoles.Administrator);
        if (!administrator && !roles.Contains(BuiltInRoles.ReadOnly)) throw new UnauthorizedAccessException();
        return (account, administrator);
    }
}
