using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class TwoFactorChallenge(RemotePasswordLogin login)
{
    public async Task<bool> HasPendingAsync(HttpContext context) =>
        (await context.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Succeeded;

    public Task<SignInResult> CompleteAsync(HttpContext context, string code, bool recovery, bool persistent, CancellationToken token) =>
        login.CompleteTwoFactorAsync(context, code, recovery, persistent, token);
}
