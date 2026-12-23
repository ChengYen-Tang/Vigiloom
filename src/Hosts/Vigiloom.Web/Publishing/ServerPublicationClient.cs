using Vigiloom.Infrastructure.Clients.Applications;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Publishing;

internal sealed class ServerPublicationClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    RemotePublicationManagement remote, PublicationPreviewReader preview, PublicDeviceHistoryReader history) : IPublicationClient
{
    public async Task<PublicationSettings?> GetAsync(string kind, Guid id, CancellationToken token)
    {
        await ActorAsync(token);
        if (!TryKind(kind, out _)) return null;
        return await remote.GetAsync(kind, id, token);
    }

    public async Task<PublicationPreview?> PreviewAsync(string kind, Guid id, CancellationToken token)
    {
        await ActorAsync(token);
        return TryKind(kind, out PublicationResourceKind type) ? await preview.ReadAsync(type, id, token) : null;
    }

    public async Task<PublicDeviceHistory?> PublishedDeviceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        await ActorAsync(token);
        return await history.ReadAsync(id, from, to, token);
    }

    public async Task<PublicationSaveResult> SaveAsync(string kind, Guid id, PublicationChange change, CancellationToken token)
    {
        Guid actor = await ActorAsync(token);
        if (!TryKind(kind, out _)) return new(PublicationSaveStatus.NotFound);
        return await remote.SaveAsync(kind, id, change, actor, token);
    }

    private static bool TryKind(string text, out PublicationResourceKind kind)
    {
        kind = text switch { "devices" => PublicationResourceKind.Device, "services" => PublicationResourceKind.Service, "groups" => PublicationResourceKind.Group, _ => 0 };
        return kind != 0;
    }

    private async Task<Guid> ActorAsync(CancellationToken token)
    {
        ClaimsPrincipal? principal = (await authentication.GetCurrentStateAsync()).User;
        if (!SessionLifetime.IsCurrent(principal) || (await identities.GetAsync(principal, token)) is not { } identity ||
            !identity.Roles.Contains(WorkspaceAccess.Administrator) || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) || actor == Guid.Empty)
            throw new UnauthorizedAccessException();
        return actor;
    }
}
