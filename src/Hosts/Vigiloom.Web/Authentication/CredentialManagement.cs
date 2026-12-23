using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class CredentialManagement(RemoteCredentialManagement client, IOptions<IdentityOptions> options)
{
    public Task<ApiCredentialPage> ListAsync(ClaimsPrincipal principal, int page, CancellationToken token,
        CredentialFilter filter = CredentialFilter.All, Guid? selectedId = null, bool allOwners = false) =>
        client.ListAsync(new(Actor(principal), page, filter, selectedId, allOwners), token);

    public Task<ApiCredentialIssueResult> IssueAsync(ClaimsPrincipal principal, string name, bool canWrite, int days, string password, CancellationToken token, TokenUse uses = TokenUse.Api) =>
        client.IssueAsync(Actor(principal), name, canWrite, days, password, token, uses);

    public Task<ApiCredentialStatus> RevokeAsync(ClaimsPrincipal principal, Guid id, string password, CancellationToken token) =>
        client.RevokeAsync(Actor(principal), id, password, token);

    private IdentityActor Actor(ClaimsPrincipal principal) => IdentityActorFactory.Create(principal, options.Value);
}

internal sealed class RemoteCredentialManagement(HttpClient client)
{
    public Task<ApiCredentialPage> ListAsync(CredentialListRequest request, CancellationToken token) =>
        SendAsync<CredentialListRequest, ApiCredentialPage>("list", request, token);
    public Task<ApiCredentialIssueResult> IssueAsync(IdentityActor actor, string name, bool canWrite, int days, string password, CancellationToken token, TokenUse uses = TokenUse.Api) =>
        SendAsync<CredentialIssueRequest, ApiCredentialIssueResult>("issue", new(actor, name, canWrite, days, password, uses), token);
    public Task<ApiCredentialStatus> RevokeAsync(IdentityActor actor, Guid id, string password, CancellationToken token) =>
        SendAsync<CredentialRevokeRequest, ApiCredentialStatus>("revoke", new(actor, id, password), token);

    private async Task<TResponse> SendAsync<TRequest, TResponse>(string action, TRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/credentials/" + action, request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty credential management response.");
    }
}
