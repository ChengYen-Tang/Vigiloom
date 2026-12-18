using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.JSInterop;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Web.Authentication;

internal sealed class ServerWorkspaceIdentityClient(AuthenticationStateProvider authentication, WorkspaceIdentityService service,
    IJSRuntime browser, IDataProtectionProvider protection, IHostApplicationLifetime host)
    : IWorkspaceIdentityClient
{
    public CancellationToken Stopping { get; } = host.ApplicationStopping;

    // A dormant circuit can be signed out by the timer while another tab renews the cookie.
    // Retain its identity only to match a fresh proof, never to authorize a request.
    private ClaimsPrincipal? lastUser;

    public async Task<WorkspaceIdentity?> GetAsync(CancellationToken cancellationToken = default)
    {
        Stopping.ThrowIfCancellationRequested();
        AuthenticationState state = await authentication.GetCurrentStateAsync().WaitAsync(cancellationToken);
        if (state.User.Identity?.IsAuthenticated == true) lastUser = state.User;
        if (lastUser is not { } user) return null;
        if (authentication is not ServerAuthenticationStateProvider server || !BrowserSession.Due(user))
            return SessionLifetime.IsCurrent(state.User) ? await service.GetAsync(state.User, cancellationToken) : null;

        string? proof;
        try { proof = await browser.InvokeAsync<string?>("vigiloomSession", cancellationToken); }
        catch (JSException exception)
        {
            throw new HttpRequestException("Could not check the browser session.", exception);
        }
        if (BrowserSession.Renew(user, proof, protection) is not { } renewed) return null;
        WorkspaceIdentity? identity = await service.GetAsync(renewed, cancellationToken);
        if (identity is null || !ReferenceEquals(state, await authentication.GetCurrentStateAsync().WaitAsync(cancellationToken))) return null;
        Stopping.ThrowIfCancellationRequested();
        if (renewed != state.User) server.SetAuthenticationState(Task.FromResult(new AuthenticationState(renewed)));
        return identity;
    }
}
