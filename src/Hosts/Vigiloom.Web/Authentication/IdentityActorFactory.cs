using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal static class IdentityActorFactory
{
    public static IdentityActor Create(ClaimsPrincipal principal, IdentityOptions options)
    {
        if (principal.HasClaim(claim => claim.Type == SessionLifetime.ExpirationClaim) && !SessionLifetime.IsCurrent(principal))
            throw new UnauthorizedAccessException();
        string? id = principal.FindFirstValue(options.ClaimsIdentity.UserIdClaimType);
        string? stamp = principal.FindFirstValue(options.ClaimsIdentity.SecurityStampClaimType);
        if (!Guid.TryParse(id, out Guid accountId) || string.IsNullOrEmpty(stamp)) throw new UnauthorizedAccessException();
        return new IdentityActor(accountId, stamp);
    }
}
