using Vigiloom.Infrastructure.Authentication;
using System.Security.Claims;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Vigiloom.Identity.Persistence;
using Microsoft.Extensions.Options;
using Vigiloom.Identity.Domain;

namespace Vigiloom.Identity.Application;

public static class CurrentAccount
{
    internal sealed record SessionRole(string Name, IdentityRoleClaim<Guid>[] Claims);
    internal sealed record Session(Account Account, SessionRole[] Roles)
    {
        public async Task<ClaimsPrincipal> CreatePrincipalAsync(UserManager<Account> users, IOptions<IdentityOptions> options,
            IUserClaimsPrincipalFactory<Account> factory)
        {
            // Only replace the stock factory's per-role queries. Custom principal factories own their claims.
            if (factory.GetType() != typeof(UserClaimsPrincipalFactory<Account, Role>))
                return await factory.CreateAsync(Account);
            ClaimsPrincipal principal = await new UserClaimsPrincipalFactory<Account>(users, options).CreateAsync(Account);
            ClaimsIdentity identity = (ClaimsIdentity)principal.Identity!;
            foreach (SessionRole role in Roles)
            {
                identity.AddClaim(new Claim(options.Value.ClaimsIdentity.RoleClaimType, role.Name));
                foreach (IdentityRoleClaim<Guid> claim in role.Claims) identity.AddClaim(claim.ToClaim());
            }
            return principal;
        }
    }

    // Share only the query plan for this EF model. Every validation reads current memberships.
    private static readonly ConditionalWeakTable<IModel, Func<IdentityAccessDbContext, Guid, IAsyncEnumerable<Session>>> SessionQueries = new();

    private static Func<IdentityAccessDbContext, Guid, IAsyncEnumerable<Session>> CompileSession(IModel model) =>
        EF.CompileAsyncQuery((IdentityAccessDbContext db, Guid id) =>
            db.Users.AsNoTracking().AsSingleQuery().Where(user => user.Id == id)
            .Select(user => new Session(user, (
                from membership in db.UserRoles
                join role in db.Roles on membership.RoleId equals role.Id
                where membership.UserId == user.Id
                select new SessionRole(role.Name!, db.RoleClaims.Where(claim => claim.RoleId == role.Id).ToArray())
            ).ToArray())));

    internal static async Task<Session?> ReadSessionAsync(IdentityAccessDbContext db, UserManager<Account> users,
        Guid id, string? stamp, bool allowLockedOut, CancellationToken token)
    {
        if (id == Guid.Empty || string.IsNullOrEmpty(stamp)) return null;
        Session? current = await SessionQueries.GetValue(db.Model, CompileSession)(db, id).SingleOrDefaultAsync(token);
        return current is not null && await IsValidAsync(users, current.Account, stamp, allowLockedOut) ? current : null;
    }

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
