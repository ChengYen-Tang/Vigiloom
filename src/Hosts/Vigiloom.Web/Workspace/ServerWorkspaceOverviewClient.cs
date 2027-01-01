using Vigiloom.Infrastructure.Clients.Overview;
using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Workspace;

internal sealed class ServerWorkspaceOverviewClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    WorkspaceOverviewReader overview) : IWorkspaceOverviewClient
{
    public Task<WorkspaceOverview?> GetDashboardAsync(Guid? groupId, int hours, CancellationToken token) =>
        ReadAsync(token, groupId, false, hours);

    public Task<WorkspaceOverview?> GetAsync(CancellationToken cancellationToken = default, Guid? groupId = null, bool includeGroups = true) =>
        ReadAsync(cancellationToken, groupId, includeGroups, null);

    private async Task<WorkspaceOverview?> ReadAsync(CancellationToken cancellationToken, Guid? groupId, bool includeGroups, int? hours)
    {
        AuthenticationState state = await authentication.GetCurrentStateAsync();
        if (!SessionLifetime.IsCurrent(state.User) || await identities.GetAsync(state.User, cancellationToken) is null) return null;
        return await overview.ReadAsync(cancellationToken, groupId, includeGroups, hours);
    }
}
