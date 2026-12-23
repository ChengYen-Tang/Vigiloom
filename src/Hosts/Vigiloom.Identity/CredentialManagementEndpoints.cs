using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;
using Vigiloom.Identity.Application;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity;

internal static class CredentialManagementEndpoints
{
    public static void MapCredentialManagementEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/identity/credentials/list", async (CredentialListRequest request, HttpContext context,
            AccountActorValidator actors, ApiCredentials credentials, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            ClaimsPrincipal? actor = await actors.FindAsync(request.Actor);
            if (actor is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!Enum.IsDefined(request.Filter)) return Results.BadRequest();
            return Results.Ok(await credentials.ListAsync(actor, request.Page, token, request.Filter, request.SelectedId, request.AllOwners));
        });
        app.MapPost("/internal/identity/credentials/issue", async (CredentialIssueRequest request, HttpContext context,
            AccountActorValidator actors, ApiCredentials credentials, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            ClaimsPrincipal? actor = await actors.FindAsync(request.Actor);
            if (actor is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await credentials.IssueAsync(actor, request.Name, request.CanWrite, request.Days, request.Password, token, request.Uses));
        });
        app.MapPost("/internal/identity/credentials/revoke", async (CredentialRevokeRequest request, HttpContext context,
            AccountActorValidator actors, ApiCredentials credentials, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            ClaimsPrincipal? actor = await actors.FindAsync(request.Actor);
            if (actor is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await credentials.RevokeAsync(actor, request.Id, request.Password, token));
        });
    }
}

internal sealed class AdministratorActorValidator(IdentityAccessDbContext db, UserManager<Account> users,
    IOptions<IdentityOptions> options, IUserClaimsPrincipalFactory<Account> factory)
{
    public async Task<ClaimsPrincipal?> FindAsync(IdentityActor actor)
    {
        if (actor.AccountId == Guid.Empty || string.IsNullOrEmpty(actor.SecurityStamp)) return null;
        ClaimsIdentity identity = new([
            new Claim(options.Value.ClaimsIdentity.UserIdClaimType, actor.AccountId.ToString("D")),
            new Claim(options.Value.ClaimsIdentity.SecurityStampClaimType, actor.SecurityStamp)
        ]);
        Account? account = await CurrentAccount.FindValidAsync(db, users, new ClaimsPrincipal(identity), options);
        return account is not null && await users.IsInRoleAsync(account, BuiltInRoles.Administrator)
            ? await factory.CreateAsync(account) : null;
    }
}
