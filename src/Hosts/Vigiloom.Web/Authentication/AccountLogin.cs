using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class AccountLogin(RemotePasswordLogin login)
{
    public Task<SignInResult> PasswordAsync(HttpContext context, string userName, string password, bool remember, CancellationToken token) =>
        login.PasswordAsync(context, userName, password, remember, token);
}

internal sealed class RemotePasswordLogin(HttpClient client, IOptions<IdentityOptions> options)
{
    public async Task<SignInResult> CompleteTwoFactorAsync(HttpContext context, string code, bool recovery, bool persistent, CancellationToken token)
    {
        AuthenticateResult challenge = await context.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme);
        string? id = challenge.Principal?.FindFirstValue(ClaimTypes.Name);
        string? stamp = challenge.Principal?.FindFirstValue(AccountCookies.TwoFactorStampClaim);
        if (!Guid.TryParse(id, out Guid accountId) || string.IsNullOrEmpty(stamp)) return SignInResult.Failed;
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/two-factor/complete",
            new CompleteTwoFactorRequest(accountId, stamp, code, recovery), token);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            return SignInResult.Failed;
        }
        if (response.StatusCode == HttpStatusCode.Conflict) return SignInResult.Failed;
        response.EnsureSuccessStatusCode();
        ValidatedCookieResponse result = await response.Content.ReadFromJsonAsync<ValidatedCookieResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty two-factor response.");
        List<Claim> claims = result.Claims.Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer)).ToList();
        claims.Add(new Claim("amr", "mfa"));
        ClaimsIdentity identity = new(claims, IdentityConstants.ApplicationScheme,
            options.Value.ClaimsIdentity.UserNameClaimType, options.Value.ClaimsIdentity.RoleClaimType);
        await context.SignOutAsync(IdentityConstants.ExternalScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        await context.SignInAsync(IdentityConstants.ApplicationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = persistent });
        return SignInResult.Success;
    }

    public async Task<SignInResult> PasswordAsync(HttpContext context, string userName, string password, bool remember, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/password-login", new PasswordLoginRequest(userName, password), token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return SignInResult.Failed;
        response.EnsureSuccessStatusCode();
        PasswordLoginResponse login = await response.Content.ReadFromJsonAsync<PasswordLoginResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty login response.");
        if (login.RequiresTwoFactor)
        {
            ClaimsIdentity challenge = new(IdentityConstants.TwoFactorUserIdScheme);
            challenge.AddClaim(new Claim(ClaimTypes.Name, login.AccountId.ToString("D")));
            challenge.AddClaim(new Claim(AccountCookies.TwoFactorStampClaim, login.SecurityStamp));
            await context.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, new ClaimsPrincipal(challenge));
            return SignInResult.TwoFactorRequired;
        }
        List<Claim> claims = login.Claims.Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer)).ToList();
        claims.Add(new Claim("amr", "pwd"));
        ClaimsIdentity identity = new(claims, IdentityConstants.ApplicationScheme,
            options.Value.ClaimsIdentity.UserNameClaimType, options.Value.ClaimsIdentity.RoleClaimType);
        await context.SignInAsync(IdentityConstants.ApplicationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = remember });
        return SignInResult.Success;
    }
}
