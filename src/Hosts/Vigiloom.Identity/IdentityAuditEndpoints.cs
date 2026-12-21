using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Operations;
using Vigiloom.Identity.Application;
using Vigiloom.Identity.Persistence;

namespace Vigiloom.Identity;

internal static class IdentityAuditEndpoints
{
    private sealed record CredentialActor(Guid Id, Guid? McpId, string Name, Guid OwnerId, string? OwnerName);

    public static void MapIdentityAuditEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/identity/audit/query", async (IdentityAuditQueryRequest request, HttpContext context,
            AdministratorActorValidator actors, IdentityAuditFeed feed, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (await actors.FindAsync(request.Actor) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.Source is not (AuditFeedSource.Accounts or AuditFeedSource.ApiCredentials) || !AuditFeedLimits.Valid(request.Query)) return Results.BadRequest();
            return Results.Ok(await feed.QueryAsync(request.Source, request.Query, token));
        });
        app.MapPost("/internal/identity/audit/names", async (IdentityAuditNamesRequest request, HttpContext context,
            AdministratorActorValidator actors, IdentityAccessDbContext db, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (await actors.FindAsync(request.Actor) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.Ids.Length > AuditFeedLimits.PageSize) return Results.BadRequest();
            Dictionary<Guid, string> names = await db.Users.AsNoTracking().Where(user => request.Ids.Contains(user.Id) && user.UserName != null)
                .ToDictionaryAsync(user => user.Id, user => user.UserName!, token);
            foreach (CredentialActor actor in await db.ApiCredentials.AsNoTracking()
                .Where(x => request.Ids.Contains(x.Id) || (x.McpActorId != null && request.Ids.Contains(x.McpActorId.Value)))
                .Select(x => new CredentialActor(x.Id, x.McpActorId, x.Name, x.CreatedBy,
                    db.Users.Where(user => user.Id == x.CreatedBy).Select(user => user.UserName).FirstOrDefault()))
                .ToArrayAsync(token))
            {
                string owner = actor.OwnerName ?? actor.OwnerId.ToString("D");
                if (request.Ids.Contains(actor.Id)) names[actor.Id] = $"{owner} · {actor.Name} · API";
                if (actor.McpId is Guid mcp && request.Ids.Contains(mcp)) names[mcp] = $"{owner} · {actor.Name} · MCP";
            }
            return Results.Ok(names);
        });
    }
}
