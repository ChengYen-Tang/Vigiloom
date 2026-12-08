using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application;

public sealed class AccountSessionRevocation(IdentityAccessDbContext db, UserManager<Account> users, IOptions<IdentityOptions> options)
{
    public async Task<bool> RevokeAsync(ClaimsPrincipal principal, CancellationToken token)
    {
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, token);
        Account? account = await CurrentAccount.FindValidAsync(db, users, principal, options, allowLockedOut: true);
        if (account is not null && !(await users.UpdateSecurityStampAsync(account)).Succeeded) return false;
        await transaction.CommitAsync(token);
        return true;
    }
}
