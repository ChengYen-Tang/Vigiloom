using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Web.Authentication;

internal sealed class AccountPasswordOperations(RemoteAccountPasswordOperations client, IOptions<IdentityOptions> options)
{
    public Task<bool?> GetSetupRequiredAsync(CancellationToken token) => client.GetSetupRequiredAsync(token);

    public Task<InitialAdministratorResult> CreateAsync(string? setupToken, string userName, string password, CancellationToken token = default) =>
        client.SendAsync<InitialAdministratorRequest, InitialAdministratorResult>("initialize", new(setupToken, userName, password), token);
    public Task<bool> RedeemAsync(string userName, string code, string password, CancellationToken token = default) =>
        client.SendAsync<RedeemPasswordRequest, bool>("redeem-password", new(userName, code, password), token);
    public Task<AccountOperationResult> ChangeAsync(ClaimsPrincipal principal, string currentPassword, string newPassword, CancellationToken token = default) =>
        client.SendAsync<ChangePasswordRequest, AccountOperationResult>("change-password", new(IdentityActorFactory.Create(principal, options.Value), currentPassword, newPassword), token);
}

internal sealed class RemoteAccountPasswordOperations(HttpClient client, ILogger<RemoteAccountPasswordOperations> logger)
{
    public async Task<bool?> GetSetupRequiredAsync(CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await client.GetFromJsonAsync<bool>("internal/identity/accounts/setup-required", timeout.Token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Could not determine first-time setup availability.");
            return null;
        }
    }

    public async Task<TResponse> SendAsync<TRequest, TResponse>(string action, TRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/accounts/" + action, request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Identity service returned an empty password operation response.");
    }
}
