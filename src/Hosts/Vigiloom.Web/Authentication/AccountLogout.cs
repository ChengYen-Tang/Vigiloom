using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Vigiloom.Web.Authentication;

internal sealed class AccountLogout(RemoteCookieValidator validator, IOptions<IdentityOptions> options)
{
    public async Task<bool> RevokeSessionsAsync(ClaimsPrincipal principal, CancellationToken token)
    {
        if (principal.HasClaim(claim => claim.Type == SessionLifetime.ExpirationClaim) && !SessionLifetime.IsCurrent(principal)) return true;
        var id = principal.FindFirstValue(options.Value.ClaimsIdentity.UserIdClaimType);
        var stamp = principal.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
        return await validator.RevokeSessionsAsync(id, stamp, token);
    }
}
