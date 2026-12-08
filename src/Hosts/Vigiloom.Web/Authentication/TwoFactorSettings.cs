using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class TwoFactorSettings(RemoteTwoFactorSettings client, IOptions<IdentityOptions> options)
{
    private IdentityClaim[]? renewalClaims;
    private TwoFactorSettingsRequest Request(ClaimsPrincipal principal, string? password = null, string? code = null) =>
        new(IdentityActorFactory.Create(principal, options.Value), password, code);

    public Task<TwoFactorSettingsState> StateAsync(ClaimsPrincipal principal, CancellationToken token) =>
        client.SendAsync<TwoFactorSettingsState>("state", Request(principal), token);
    public Task<TwoFactorResult> BeginAsync(ClaimsPrincipal principal, string password, CancellationToken token) =>
        InvokeAsync("begin", Request(principal, password: password), token);
    public Task<TwoFactorResult> EnableAsync(ClaimsPrincipal principal, string code, CancellationToken token) =>
        InvokeAsync("enable", Request(principal, code: code), token);
    public Task<TwoFactorResult> DisableAsync(ClaimsPrincipal principal, string password, string code, CancellationToken token) =>
        InvokeAsync("disable", Request(principal, password, code), token);

    private async Task<TwoFactorResult> InvokeAsync(string action, TwoFactorSettingsRequest request, CancellationToken token)
    {
        TwoFactorSettingsResponse response = await client.SendAsync<TwoFactorSettingsResponse>(action, request, token);
        renewalClaims = response.Claims;
        return new((TwoFactorStatus)response.Status, response.Key, response.RecoveryCodes);
    }

    public async Task RenewCookieAsync(HttpContext context, bool persistent)
    {
        if (renewalClaims is null) throw new InvalidOperationException("Identity service did not return a renewed identity.");
        IEnumerable<Claim> claims = renewalClaims.Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer));
        ClaimsIdentity identity = new(claims, IdentityConstants.ApplicationScheme,
            options.Value.ClaimsIdentity.UserNameClaimType, options.Value.ClaimsIdentity.RoleClaimType);
        ClaimsPrincipal principal = new(identity);
        await context.SignInAsync(IdentityConstants.ApplicationScheme, principal, new AuthenticationProperties { IsPersistent = persistent });
        context.User = principal;
    }
}

internal sealed class RemoteTwoFactorSettings(HttpClient client)
{
    public async Task<T> SendAsync<T>(string action, TwoFactorSettingsRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/two-factor/settings/" + action, request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty two-factor settings response.");
    }
}
