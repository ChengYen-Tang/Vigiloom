using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Resources.Application.Publishing;

namespace Vigiloom.Resources.Publication;

internal static class PublicationEndpoints
{
    public static void MapPublicationManagement(this WebApplication app)
    {
        RouteGroupBuilder settings = app.MapGroup("/api/v1/admin/publications").RequireAuthorization(WorkspaceAccess.Administrator);
        settings.MapGet("/{kind}/{id:guid}", async (string kind, Guid id, PublicationSettingsManager manager, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryKind(kind, out PublicationResourceKind resourceKind)) return Results.NotFound();
            return await manager.GetAsync(resourceKind, id, token) is { } result ? Results.Ok(result) : Results.NotFound();
        });
        settings.MapPut("/{kind}/{id:guid}", async (string kind, Guid id, PublicationChange change, PublicationSettingsManager manager, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryKind(kind, out PublicationResourceKind resourceKind)) return Results.NotFound();
            return await ApiMutation.ExecuteAsync(context, async actor =>
            {
                PublicationSaveResult result = await manager.SetAsync(resourceKind, id, change, actor, token);
                return result.Status switch
                {
                    PublicationSaveStatus.Updated => Results.Ok(result.Settings),
                    PublicationSaveStatus.NotFound => Results.NotFound(),
                    PublicationSaveStatus.Invalid => Results.BadRequest(),
                    _ => Results.Conflict()
                };
            }, allowApiCredential: false);
        });
    }

    public static void MapInternalPublicationManagement(this RouteGroupBuilder api)
    {
        RouteGroupBuilder group = api.MapGroup("/publication-management");
        group.MapGet("/{kind}/{id:guid}", async (string kind, Guid id, PublicationSettingsManager manager, CancellationToken token) =>
            TryKind(kind, out PublicationResourceKind type) && await manager.GetAsync(type, id, token) is { } item ? Results.Ok(item) : Results.NotFound());
        group.MapPut("/{kind}/{id:guid}", async (string kind, Guid id, PublicationManagementRequest<PublicationChange> request, PublicationSettingsManager manager, CancellationToken token) =>
            TryKind(kind, out PublicationResourceKind type) ? Results.Ok(await manager.SetAsync(type, id, request.Input, request.ActorId, token)) : Results.NotFound());
    }

    private static bool TryKind(string text, out PublicationResourceKind kind)
    {
        kind = text switch { "devices" => PublicationResourceKind.Device, "services" => PublicationResourceKind.Service, "groups" => PublicationResourceKind.Group, _ => 0 };
        return kind != 0;
    }
}
