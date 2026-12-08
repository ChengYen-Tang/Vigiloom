using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class AccountManagement(RemoteAccountManagement client, IOptions<IdentityOptions> options)
{
    private AccountManagementRequest Request(ClaimsPrincipal actor, Guid id = default, int page = 1, string? userName = null, string? role = null, string? password = null) =>
        new(IdentityActorFactory.Create(actor, options.Value), id, page, userName, role, password);

    public Task<AccountPage> ListAsync(ClaimsPrincipal actor, int page = 1, CancellationToken token = default) =>
        client.SendAsync<AccountPage>("list", Request(actor, page: page), token);
    public Task<AccountSummary?> GetAsync(ClaimsPrincipal actor, Guid id, CancellationToken token = default) =>
        client.GetAsync(Request(actor, id), token);
    public Task<ResetCodeResult> CreateAsync(ClaimsPrincipal actor, string userName, string role, CancellationToken token = default) =>
        client.SendAsync<ResetCodeResult>("create", Request(actor, userName: userName, role: role), token);
    public Task<AccountOperationResult> RenameAsync(ClaimsPrincipal actor, Guid id, string userName, CancellationToken token = default) =>
        client.SendAsync<AccountOperationResult>("rename", Request(actor, id, userName: userName), token);
    public Task<AccountOperationResult> SetRoleAsync(ClaimsPrincipal actor, Guid id, string role, CancellationToken token = default) =>
        client.SendAsync<AccountOperationResult>("role", Request(actor, id, role: role), token);
    public Task<AccountOperationResult> DeleteAsync(ClaimsPrincipal actor, Guid id, CancellationToken token = default) =>
        client.SendAsync<AccountOperationResult>("delete", Request(actor, id), token);
    public Task<ResetCodeResult> IssuePasswordResetAsync(ClaimsPrincipal actor, Guid id, CancellationToken token = default) =>
        client.SendAsync<ResetCodeResult>("reset-password", Request(actor, id), token);
    public Task<AccountOperationResult> ResetTwoFactorAsync(ClaimsPrincipal actor, Guid id, string password, CancellationToken token = default) =>
        client.SendAsync<AccountOperationResult>("reset-two-factor", Request(actor, id, password: password), token);
}

internal sealed class RemoteAccountManagement(HttpClient client)
{
    public async Task<AccountSummary?> GetAsync(AccountManagementRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/accounts/get", request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await ReadAsync<AccountSummary>(response, token);
    }
    public async Task<T> SendAsync<T>(string action, AccountManagementRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/accounts/" + action, request, token);
        return await ReadAsync<T>(response, token);
    }
    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty account management response.");
    }
}
