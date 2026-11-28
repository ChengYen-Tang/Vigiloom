using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Vigiloom.Web.Authentication;

internal static class AccountCookies
{
    internal const string TwoFactorStampClaim = "Vigiloom.TwoFactorSecurityStamp";

    internal static async Task SignOutAsync(HttpContext context)
    {
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);
        await context.SignOutAsync(IdentityConstants.ExternalScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
    }
}
