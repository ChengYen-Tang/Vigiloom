using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace Vigiloom.Web.Authentication;

internal sealed class IdentityRevalidatingAuthenticationStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly CancellationTokenRegistration shutdown;

    public IdentityRevalidatingAuthenticationStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime host) : base(loggerFactory)
    {
        this.scopeFactory = scopeFactory;
        // Disconnected circuits can outlive the host's root service provider.
        shutdown = host.ApplicationStopping.Register(static state => ((IDisposable)state!).Dispose(), this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) shutdown.Unregister();
        base.Dispose(disposing);
    }

    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        RevalidateAsync(authenticationState.User, cancellationToken);

    internal async Task<bool> RevalidateAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (shutdown.Token.IsCancellationRequested || !SessionLifetime.IsCurrent(principal)) return false;
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RemoteWorkspaceIdentity>()
            .ValidateAsync(principal, cancellationToken, allowLockedOut: true) is not null;
    }
}
