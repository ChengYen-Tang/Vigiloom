using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;

namespace Vigiloom.Web.Authentication;

// A server circuit can only extend its snapshot after the browser presents a valid,
// renewed cookie. The proof is scoped to this sign-in and cannot authenticate requests.
internal static class BrowserSession
{
    private const string SessionKey = "Vigiloom.BrowserSession";
    private const string RenewAfter = "Vigiloom.RenewAfterUnixMs";

    internal static Task SigningInAsync(CookieSigningInContext context)
    {
        if (context.Properties.IsPersistent && context.Properties.IssuedUtc is { } issued)
            context.Properties.ExpiresUtc = issued.AddDays(30);
        context.Properties.Items[SessionKey] = Guid.CreateVersion7().ToString("N");
        return Task.CompletedTask;
    }

    internal static void AttachLifetime(CookieValidatePrincipalContext context)
    {
        if (context.Principal?.Identity is not ClaimsIdentity identity || context.Properties.ExpiresUtc is not { } expires) return;
        SetTime(identity, SessionLifetime.ExpirationClaim, expires.ToUnixTimeMilliseconds());
        if (!context.Options.SlidingExpiration || context.Properties.AllowRefresh == false ||
            context.Properties.IssuedUtc is not { } issued) return;
        // Older, still-valid tickets predate the per-login key. Upgrade only after validation.
        if (!context.Properties.Items.TryGetValue(SessionKey, out string? key) || key is null)
        {
            context.Properties.Items[SessionKey] = key = Guid.CreateVersion7().ToString("N");
            if (context.Properties.IsPersistent) context.Properties.ExpiresUtc = issued.AddDays(30);
            context.ShouldRenew = true;
        }
        identity.AddClaim(new Claim(SessionKey, key));
        SetTime(identity, RenewAfter, (issued + (expires - issued) / 2).ToUnixTimeMilliseconds());
    }

    private static void SetTime(ClaimsIdentity identity, string type, long value)
    {
        if (identity.FindFirst(type) is { } old) identity.RemoveClaim(old);
        identity.AddClaim(new Claim(type, value.ToString(CultureInfo.InvariantCulture)));
    }

    internal static bool Due(ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue(RenewAfter), CultureInfo.InvariantCulture, out long renew) &&
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > renew;

    internal static IResult Read(HttpContext context, IDataProtectionProvider protection)
    {
        context.Response.Headers.CacheControl = "no-store";
        ClaimsPrincipal user = context.User;
        if (user.FindFirstValue(SessionKey) is not string key || !SessionLifetime.IsCurrent(user)) return Results.Unauthorized();
        string times = $"{user.FindFirstValue(RenewAfter)}:{user.FindFirstValue(SessionLifetime.ExpirationClaim)}";
        return Results.Text(protection.CreateProtector(SessionKey, key).Protect(times));
    }

    internal static ClaimsPrincipal? Renew(ClaimsPrincipal user, string? proof, IDataProtectionProvider protection)
    {
        if (proof is null || user.FindFirstValue(SessionKey) is not string key ||
            user.Identity is not ClaimsIdentity identity ||
            !long.TryParse(identity.FindFirst(SessionLifetime.ExpirationClaim)?.Value, CultureInfo.InvariantCulture, out long previous)) return null;
        string[] times;
        try { times = protection.CreateProtector(SessionKey, key).Unprotect(proof).Split(':'); }
        catch (CryptographicException) { return null; }
        if (times.Length != 2 || !long.TryParse(times[0], CultureInfo.InvariantCulture, out long renew) ||
            !long.TryParse(times[1], CultureInfo.InvariantCulture, out long expires) ||
            expires <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return null;
        // The first check may itself cause a Set-Cookie. The next check sees that new ticket.
        if (expires < previous) return null;
        if (expires == previous) return user;
        ClaimsIdentity updated = identity.Clone();
        SetTime(updated, SessionLifetime.ExpirationClaim, expires);
        SetTime(updated, RenewAfter, renew);
        return new ClaimsPrincipal(updated);
    }
}
