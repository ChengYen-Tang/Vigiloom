using Vigiloom.Infrastructure.Clients.Packages;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.Agent;
using Vigiloom.Web.AgentPackages;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.AgentVersions;

internal sealed class ServerAgentVersionClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    IAgentAssignments assignments, IAgentPackageQuery packages, RemoteAgentPackageLibrary library) : IAgentVersionClient, IAgentFleetClient
{
    public async Task<FleetPage> ReadAsync(FleetQuery query, CancellationToken token)
    {
        await ActorAsync(true, token);
        return await library.ReadAsync(query, token);
    }

    public async Task<FleetOutcome[]> AssignAsync(FleetChange[] changes, CancellationToken token) =>
        await library.AssignAsync(new(await ActorAsync(true, token), changes), token);

    public async Task<AgentVersionAssignmentView?> GetAsync(Guid agentId, CancellationToken token)
    { await ActorAsync(false, token); return await assignments.GetAsync(agentId, token); }

    public async Task<AgentPackagePage> PackagesAsync(int page, CancellationToken token)
    { await ActorAsync(false, token); return await packages.GetAsync(page, token); }

    public async Task<VersionAssignmentResult> SetAsync(Guid agentId, AgentVersionAssignmentUpdate update, CancellationToken token) =>
        await assignments.SetAsync(agentId, update.PackageId, update.Revision, await ActorAsync(true, token), token);

    private async Task<Guid> ActorAsync(bool administrator, CancellationToken token)
    {
        ClaimsPrincipal? principal = (await authentication.GetCurrentStateAsync()).User;
        WorkspaceIdentity? identity = await identities.GetAsync(principal, token);
        if (!SessionLifetime.IsCurrent(principal) || identity is null ||
            !(identity.Roles.Contains(WorkspaceAccess.Administrator) || !administrator && identity.Roles.Contains(WorkspaceAccess.ReadOnly)) ||
            !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) || actor == Guid.Empty)
            throw new UnauthorizedAccessException();
        return actor;
    }
}
