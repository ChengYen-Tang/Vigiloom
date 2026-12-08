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

    public async Task<PublicationTemplatePage> TemplatesAsync(int page, CancellationToken token)
    { await ActorAsync(token); return await remote.TemplatesAsync(page, token); }
    public async Task<PublicationTemplateItem?> TemplateAsync(Guid id, CancellationToken token)
    { await ActorAsync(token); return await remote.TemplateAsync(id, token); }
    public async Task<PublicationTemplateItem?> DefaultTemplateAsync(CancellationToken token)
    { await ActorAsync(token); return await remote.DefaultAsync(token); }
    public async Task<TemplateOperationResult<PublicationImpact>> TemplateImpactAsync(Guid id, int page, CancellationToken token)
    {
        await ActorAsync(token);
        return await remote.ImpactAsync(id, page, token);
    }

    public async Task<TemplateOperationResult<PublicationTemplateItem>> CreateTemplateAsync(CreatePublicationTemplate input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.CreateAsync(input, actor, token); }
    public async Task<TemplateOperationResult<PublicationTemplateItem>> SetDefaultTemplateAsync(Guid id, SetDefaultPublicationTemplate input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.SetDefaultAsync(id, input, actor, token); }
    public async Task<TemplateOperationResult<PublicationTemplateUpdatePreview>> PreviewTemplateUpdateAsync(Guid id, PublicationTemplateUpdate input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.PreviewUpdateAsync(id, input, actor, token); }
    public async Task<TemplateOperationResult<PublicationTemplateItem>> ConfirmTemplateUpdateAsync(Guid id, ConfirmPublicationTemplateUpdate input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.ConfirmUpdateAsync(id, input, actor, token); }
    public async Task<TemplateOperationResult<PublicationTemplateRetirementPreview>> PreviewTemplateRetirementAsync(Guid id, PublicationTemplateRetirement input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.PreviewRetireAsync(id, input, actor, token); }
    public async Task<TemplateOperationResult<bool>> ConfirmTemplateRetirementAsync(Guid id, ConfirmPublicationTemplateRetirement input, CancellationToken token)
    { Guid actor = await ActorAsync(token); return await remote.ConfirmRetireAsync(id, input, actor, token); }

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
        ClaimsPrincipal? principal = (await authentication.GetAuthenticationStateAsync()).User;
        if (!SessionLifetime.IsCurrent(principal) || (await identities.GetAsync(principal, token)) is not { } identity ||
            !identity.Roles.Contains(WorkspaceAccess.Administrator) || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) || actor == Guid.Empty)
            throw new UnauthorizedAccessException();
        return actor;
    }
}
