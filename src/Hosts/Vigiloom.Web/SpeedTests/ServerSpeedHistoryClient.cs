using Vigiloom.Infrastructure.Clients.Network;
using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.SpeedTests;

internal sealed class ServerSpeedHistoryClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities, RemoteSpeedHistory history) : ISpeedHistoryClient
{
    public async Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token)
    {
        AuthenticationState state = await authentication.GetCurrentStateAsync();
        if (state.User.Identity?.IsAuthenticated == true || query.Search is not null) await AuthorizeAsync(state, token);
        if (!SpeedHistoryValidation.Valid(query)) throw new ArgumentException("Invalid speed history query.");
        return await history.QueryAsync(query, token);
    }
    public async Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token)
    {
        await AuthorizeAsync(await authentication.GetCurrentStateAsync(), token);
        return await history.GetAsync(id, token);
    }
    private async Task AuthorizeAsync(AuthenticationState state, CancellationToken token)
    {
        if (!SessionLifetime.IsCurrent(state.User) || await identities.GetAsync(state.User, token) is null) throw new UnauthorizedAccessException();
    }
}
