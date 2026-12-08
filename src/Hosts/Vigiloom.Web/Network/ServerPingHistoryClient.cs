using Microsoft.AspNetCore.Components.Authorization;
using System.Net.Http.Json;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Devices;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Network;

internal sealed class ServerPingHistoryClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    IDeviceManagement devices, RemotePingHistory history) : IPingHistoryClient
{
    public async Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, CancellationToken token)
    {
        AuthenticationState? state = await authentication.GetAuthenticationStateAsync();
        if (!SessionLifetime.IsCurrent(state.User) || await identities.GetAsync(state.User, token) is null) throw new UnauthorizedAccessException();
        if (!PingHistoryValidation.Valid(query)) throw new ArgumentException("Invalid Ping history query.");
        if (await devices.GetAsync(query.DeviceId, token) is null) return null;
        return await history.QueryAsync(query, token);
    }
}

internal sealed class RemotePingHistory(HttpClient client)
{
    public async Task<PingHistoryPage> QueryAsync(PingHistoryQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/ping/history", query, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token)
            ?? throw new InvalidOperationException("Network service returned empty Ping history.");
    }
}
