using Vigiloom.Infrastructure.Authentication;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Identity.Persistence;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;

namespace Vigiloom.Identity.Application;

public static class CurrentAccount
{
    // A read-only check must see the database value even if a stale account is already tracked.
    internal static async Task<Account?> ReadValidAsync(IdentityAccessDbContext db, UserManager<Account> users,
        Guid id, string? stamp, bool allowLockedOut, CancellationToken token)
    {
        if (id == Guid.Empty || string.IsNullOrEmpty(stamp)) return null;
        Account? account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == id, token);
        return account is not null && await IsValidAsync(users, account, stamp, allowLockedOut) ? account : null;
    }

    public static async Task<Account?> FindValidAsync(IdentityAccessDbContext db, UserManager<Account> users, ClaimsPrincipal principal, IOptions<IdentityOptions> options, bool allowLockedOut = false)
    {
        string? id = users.GetUserId(principal);
        string? stamp = principal.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
        if (principal.HasClaim(claim => claim.Type == SessionLifetime.ExpirationClaim) && !SessionLifetime.IsCurrent(principal)) return null;
        if (id is null || stamp is null) return null;
        Account? account = await users.FindByIdAsync(id);
        if (account is null) return null;
        // Cookie validation may have tracked an older copy before this request obtained the mutation lock.
        await db.Entry(account).ReloadAsync();
        return db.Entry(account).State != EntityState.Detached && await IsValidAsync(users, account, stamp, allowLockedOut) ? account : null;
    }

    private static async Task<bool> IsValidAsync(UserManager<Account> users, Account account, string stamp, bool allowLockedOut) =>
        stamp == await users.GetSecurityStampAsync(account) && (allowLockedOut || !await users.IsLockedOutAsync(account));
}
