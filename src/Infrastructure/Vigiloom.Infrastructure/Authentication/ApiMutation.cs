using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Authentication;

public static class ApiMutation
{
    public static async Task<IResult> ExecuteAsync(HttpContext context, Func<Guid, Task<IResult>> operation, bool allowApiCredential = true)
    {
        ClaimsIdentity? apiIdentity = allowApiCredential ? context.User.Identities.FirstOrDefault(identity => identity.AuthenticationType == ApiCredentialHandler.SchemeName && identity.HasClaim("scope", "monitoring.write")) : null;
        ClaimsPrincipal? cookiePrincipal = null;
        if (apiIdentity is null)
        {
            AuthenticateResult? cookie = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
            if (!cookie.Succeeded || cookie.Principal is null) return Results.Forbid();
            cookiePrincipal = cookie.Principal;
            ClaimsPrincipal original = context.User;
            context.User = cookiePrincipal;
            try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            finally { context.User = original; }
        }
        string? id = apiIdentity?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? cookiePrincipal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(id, out Guid actor) && actor != Guid.Empty ? await operation(actor) : Results.Forbid();
    }

}
