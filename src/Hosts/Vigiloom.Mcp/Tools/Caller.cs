using System.Security.Claims;

namespace Vigiloom.Mcp.Tools;

internal static class Caller
{
    public static Guid ActorId(this IHttpContextAccessor http) =>
        Guid.Parse(http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException());
}
