using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity.Application;

/// <summary>Administrative account operations and their transactional audit records.</summary>
public sealed class AccountAdministration(
    IdentityAccessDbContext db,
    UserManager<Account> users,
    IAuthorizationService authorization,
    IOptions<IdentityOptions> identityOptions)
{
    public async Task<AccountPage> ListAsync(ClaimsPrincipal actor, int page = 1, CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        const int pageSize = 50;
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, int.MaxValue / pageSize);
        int count = await db.Users.CountAsync(cancellationToken);
        var accounts = await db.Users.AsNoTracking().OrderBy(user => user.UserName).ThenBy(user => user.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(user => new { user.Id, user.UserName }).ToListAsync(cancellationToken);
        Guid[] accountIds = accounts.Select(user => user.Id).ToArray();
        var roles = await (from membership in db.UserRoles.AsNoTracking()
                           join role in db.Roles.AsNoTracking() on membership.RoleId equals role.Id
                           where accountIds.Contains(membership.UserId)
                           select new { membership.UserId, role.Name }).ToListAsync(cancellationToken);
        ILookup<Guid, string> byAccount = roles.ToLookup(role => role.UserId, role => role.Name ?? "");
        return new AccountPage(accounts.Select(user => new AccountSummary(user.Id, user.UserName ?? "", byAccount[user.Id].ToArray())).ToArray(), count, page, pageSize);
    }

    public async Task<AccountSummary?> GetAsync(ClaimsPrincipal actor, Guid accountId, CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        var account = await db.Users.AsNoTracking().Where(user => user.Id == accountId)
            .Select(user => new { user.Id, user.UserName }).SingleOrDefaultAsync(cancellationToken);
        if (account is null) return null;
        string[] roles = await (from membership in db.UserRoles.AsNoTracking()
                           join role in db.Roles.AsNoTracking() on membership.RoleId equals role.Id
                           where membership.UserId == accountId
                           select role.Name ?? "").ToArrayAsync(cancellationToken);
        return new AccountSummary(account.Id, account.UserName ?? "", roles);
    }

    public async Task<ResetCodeResult> CreateAsync(ClaimsPrincipal actor, string userName, string role,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        if (!IsSupportedRole(role)) return new(AccountOperationResult.InvalidRole, null);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account account = new() { UserName = userName };
        IdentityResult? created = await users.CreateAsync(account);
        if (!created.Succeeded) return new(AccountOperationFailure.From(created), null);
        IdentityResult? assigned = await users.AddToRoleAsync(account, role);
        if (!assigned.Succeeded) return new(AccountOperationFailure.From(assigned), null);
        string code = await users.GeneratePasswordResetTokenAsync(account);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, account.Id, "AccountCreated", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(AccountOperationResult.Success, code, account.Id);
    }

    public async Task<AccountOperationResult> RenameAsync(ClaimsPrincipal actor, Guid accountId, string userName,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account? account = await users.FindByIdAsync(accountId.ToString());
        if (account is null) return AccountOperationResult.NotFound;
        if (account.UserName == userName) return AccountOperationResult.Success;
        IdentityResult? renamed = await users.SetUserNameAsync(account, userName);
        if (!renamed.Succeeded) return AccountOperationFailure.From(renamed);
        IdentityResult? rotated = await users.UpdateSecurityStampAsync(account);
        if (!rotated.Succeeded) return AccountOperationFailure.From(rotated);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, accountId, "AccountRenamed", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountOperationResult.Success;
    }

    public async Task<AccountOperationResult> SetRoleAsync(ClaimsPrincipal actor, Guid accountId, string role,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        if (!IsSupportedRole(role)) return AccountOperationResult.InvalidRole;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account? account = await users.FindByIdAsync(accountId.ToString());
        if (account is null) return AccountOperationResult.NotFound;
        IList<string> current = await users.GetRolesAsync(account);
        if (current.Count == 1 && current[0] == role) return AccountOperationResult.Success;
        if (current.Contains(BuiltInRoles.Administrator) && role != BuiltInRoles.Administrator &&
            !await HasOtherAvailableAdministratorAsync(accountId, cancellationToken))
            return AccountOperationResult.LastAdministrator;
        IdentityResult? removed = await users.RemoveFromRolesAsync(account, current);
        if (!removed.Succeeded) return AccountOperationFailure.From(removed);
        IdentityResult? assigned = await users.AddToRoleAsync(account, role);
        if (!assigned.Succeeded) return AccountOperationFailure.From(assigned);
        IdentityResult? refreshed = await users.UpdateSecurityStampAsync(account);
        if (!refreshed.Succeeded) return AccountOperationFailure.From(refreshed);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, accountId, "AccountRoleChanged", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountOperationResult.Success;
    }

    public async Task<AccountOperationResult> DeleteAsync(ClaimsPrincipal actor, Guid accountId,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        if (actorId == accountId) return AccountOperationResult.SelfDeletion;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account? account = await users.FindByIdAsync(accountId.ToString());
        if (account is null) return AccountOperationResult.NotFound;
        if (await users.IsInRoleAsync(account, BuiltInRoles.Administrator) &&
            !await HasOtherAvailableAdministratorAsync(accountId, cancellationToken))
            return AccountOperationResult.LastAdministrator;
        IdentityResult? deleted = await users.DeleteAsync(account);
        if (!deleted.Succeeded) return AccountOperationFailure.From(deleted);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, accountId, "AccountDeleted", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountOperationResult.Success;
    }

    public async Task<ResetCodeResult> IssuePasswordResetAsync(ClaimsPrincipal actor, Guid accountId,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account? account = await users.FindByIdAsync(accountId.ToString());
        if (account is null) return new(AccountOperationResult.NotFound, null);
        if (await users.IsInRoleAsync(account, BuiltInRoles.Administrator) &&
            !await HasOtherAvailableAdministratorAsync(accountId, cancellationToken))
            return new(AccountOperationResult.LastAdministrator, null);
        if (await users.HasPasswordAsync(account))
        {
            IdentityResult? removed = await users.RemovePasswordAsync(account);
            if (!removed.Succeeded) return new(AccountOperationFailure.From(removed), null);
        }
        IdentityResult? rotated = await users.UpdateSecurityStampAsync(account);
        if (!rotated.Succeeded) return new(AccountOperationFailure.From(rotated), null);
        string code = await users.GeneratePasswordResetTokenAsync(account);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, accountId, "PasswordResetIssued", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(AccountOperationResult.Success, code);
    }

    public async Task<AccountOperationResult> ResetTwoFactorAsync(ClaimsPrincipal actor, Guid accountId, string administratorPassword,
        CancellationToken cancellationToken = default)
    {
        Guid actorId = await EnsureAdministratorAsync(actor);
        if (actorId == accountId) return AccountOperationResult.SelfTwoFactorReset;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await AccountMutationLock.AcquireAsync(db, cancellationToken);
        await EnsureCurrentAdministratorAsync(actor, actorId);
        Account? administrator = await users.FindByIdAsync(actorId.ToString());
        if (administrator is null || !await users.CheckPasswordAsync(administrator, administratorPassword))
            return AccountOperationResult.InvalidCredentials;
        Account? account = await users.FindByIdAsync(accountId.ToString());
        if (account is null) return AccountOperationResult.NotFound;
        if (!await users.GetTwoFactorEnabledAsync(account)) return AccountOperationResult.Success;
        IdentityResult? disabled = await users.SetTwoFactorEnabledAsync(account, false);
        if (!disabled.Succeeded) return AccountOperationFailure.From(disabled);
        IdentityResult? removed = await users.RemoveAuthenticationTokenAsync(account, ProtectedUserStore.InternalProvider, ProtectedUserStore.AuthenticatorKeyName);
        if (!removed.Succeeded) return AccountOperationFailure.From(removed);
        _ = await users.GenerateNewTwoFactorRecoveryCodesAsync(account, 0);
        IdentityResult? rotated = await users.UpdateSecurityStampAsync(account);
        if (!rotated.Succeeded) return AccountOperationFailure.From(rotated);
        db.AccountAuditEvents.Add(new AccountAuditEvent(actorId, accountId, "TwoFactorResetByAdministrator", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountOperationResult.Success;
    }

    private async Task<Guid> EnsureAdministratorAsync(ClaimsPrincipal actor)
    {
        if (!(await authorization.AuthorizeAsync(actor, BuiltInRoles.Administrator)).Succeeded ||
            !Guid.TryParse(users.GetUserId(actor), out Guid actorId) || actorId == Guid.Empty)
            throw new UnauthorizedAccessException("Administrator authorization is required.");
        return actorId;
    }

    private async Task EnsureCurrentAdministratorAsync(ClaimsPrincipal principal, Guid actorId)
    {
        // A request may wait for the lock while another administrator changes or revokes its actor.
        Account? account = await CurrentAccount.FindValidAsync(db, users, principal, identityOptions);
        if (account is null || account.Id != actorId || !await users.IsInRoleAsync(account, BuiltInRoles.Administrator))
            throw new UnauthorizedAccessException("Administrator authorization is no longer valid.");
    }

    private Task<bool> HasOtherAvailableAdministratorAsync(Guid excluded, CancellationToken token)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return (from account in db.Users
                join membership in db.UserRoles on account.Id equals membership.UserId
                join role in db.Roles on membership.RoleId equals role.Id
                where account.Id != excluded && role.NormalizedName == "ADMINISTRATOR" &&
                    account.PasswordHash != null && account.PasswordHash != "" &&
                    (!account.LockoutEnabled || account.LockoutEnd == null || account.LockoutEnd <= now)
                select account.Id).AnyAsync(token);
    }

    private static bool IsSupportedRole(string role) => role is BuiltInRoles.Administrator or BuiltInRoles.ReadOnly;
}

