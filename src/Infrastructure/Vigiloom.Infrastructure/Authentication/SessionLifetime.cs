using System.Globalization;
using System.Security.Claims;

namespace Vigiloom.Infrastructure.Authentication;

public static class SessionLifetime
{
    public const string ExpirationClaim = "Vigiloom.SessionExpiresUnixMs";

    public static bool IsCurrent(ClaimsPrincipal principal)
    {
        string? value = principal.FindFirstValue(ExpirationClaim);
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long expires) &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < expires;
    }
}
