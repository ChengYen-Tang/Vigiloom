using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application;

public sealed class SelfPasswordChange(IdentityAccessDbContext db, UserManager<Account> users, IOptions<IdentityOptions> options)
{
    public async Task<AccountOperationResult> ChangeAsync(ClaimsPrincipal principal, string currentPassword, string newPassword,
        CancellationToken cancellationToken = default)
    {
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        Account account = await CurrentAccount.FindValidAsync(db, users, principal, options)
            ?? throw new UnauthorizedAccessException("The account session is no longer valid.");
        IdentityResult? changed = await users.ChangePasswordAsync(account, currentPassword, newPassword);
        if (!changed.Succeeded) return AccountOperationFailure.From(changed);
        db.AccountAuditEvents.Add(new AccountAuditEvent(account.Id, account.Id, "PasswordChanged", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountOperationResult.Success;
    }
}
