using System.Security.Claims;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Web.Authentication;

internal sealed class WorkspaceIdentityService(IServiceScopeFactory scopes)
{
    public async Task<WorkspaceIdentity?> GetAsync(ClaimsPrincipal principal, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RemoteWorkspaceIdentity>().GetAsync(principal, token);
    }
}
