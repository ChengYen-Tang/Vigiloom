using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application;

public sealed class ApiCredentials(IdentityAccessDbContext db, UserManager<Account> users,
    IAuthorizationService authorization, IOptions<IdentityOptions> options)
{
    public async Task<ApiCredentialPage> ListAsync(ClaimsPrincipal actor, int page = 1, CancellationToken token = default)
    {
        await EnsureAdministratorAsync(actor);
        const int pageSize = 50;
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, int.MaxValue / pageSize);
        int count = await db.ApiCredentials.CountAsync(token);
        ApiCredentialSummary[] credentials = await db.ApiCredentials.AsNoTracking().OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new ApiCredentialSummary(x.Id, x.Name, x.CanWrite, x.CreatedAt, x.ExpiresAt, x.RevokedAt))
            .Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(token);
        return new(credentials, count, page, pageSize);
    }

    public async Task<ApiCredentialIssueResult> IssueAsync(ClaimsPrincipal actor, string name, bool canWrite, int days,
        string password, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || days is < 1 or > 365)
            return new(ApiCredentialStatus.InvalidInput, null);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, token);
        Account? account = await EnsureAdministratorAsync(actor);
        if (!await users.CheckPasswordAsync(account, password)) return new(ApiCredentialStatus.InvalidPassword, null);
        byte[] secretBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            ApiCredential credential = new(name.Trim(), SHA256.HashData(secretBytes), canWrite,
                DateTimeOffset.UtcNow.AddDays(days), account.Id);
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
        Account? account = await EnsureAdministratorAsync(actor);
        if (!await users.CheckPasswordAsync(account, password)) return ApiCredentialStatus.InvalidPassword;
        ApiCredential? credential = await db.ApiCredentials.SingleOrDefaultAsync(x => x.Id == id, token);
        if (credential is null) return ApiCredentialStatus.NotFound;
        if (credential.RevokedAt is null)
        {
            credential.Revoke(DateTimeOffset.UtcNow);
            db.ApiCredentialAuditEvents.Add(new ApiCredentialAuditEvent(account.Id, id, "ApiCredentialRevoked", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(token);
        return ApiCredentialStatus.Success;
    }

    private async Task<Account> EnsureAdministratorAsync(ClaimsPrincipal principal)
    {
        if (!(await authorization.AuthorizeAsync(principal, BuiltInRoles.Administrator)).Succeeded)
            throw new UnauthorizedAccessException();
        Account? account = await CurrentAccount.FindValidAsync(db, users, principal, options);
        if (account is null || !await users.IsInRoleAsync(account, BuiltInRoles.Administrator))
            throw new UnauthorizedAccessException();
        return account;
    }
}

