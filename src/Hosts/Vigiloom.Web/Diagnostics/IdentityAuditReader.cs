using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Operations;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Diagnostics;

internal sealed class IdentityAuditReader(RemoteIdentityAuditReader client, IOptions<IdentityOptions> options)
{
    public Task<AuditFeedPage> QueryAsync(ClaimsPrincipal principal, AuditFeedSource source, OperationAuditQuery query, CancellationToken token) =>
        client.QueryAsync(new(IdentityActorFactory.Create(principal, options.Value), source, query), token);
    public Task<Dictionary<Guid, string>> NamesAsync(ClaimsPrincipal principal, Guid[] ids, CancellationToken token) =>
        client.NamesAsync(new(IdentityActorFactory.Create(principal, options.Value), ids), token);
}

internal sealed class RemoteIdentityAuditReader(HttpClient client)
{
    public Task<AuditFeedPage> QueryAsync(IdentityAuditQueryRequest request, CancellationToken token) => SendAsync<IdentityAuditQueryRequest, AuditFeedPage>("query", request, token);
    public Task<Dictionary<Guid, string>> NamesAsync(IdentityAuditNamesRequest request, CancellationToken token) => SendAsync<IdentityAuditNamesRequest, Dictionary<Guid, string>>("names", request, token);
    private async Task<TResponse> SendAsync<TRequest, TResponse>(string action, TRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/audit/" + action, request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty audit response.");
    }
}
