using Microsoft.AspNetCore.Components.Authorization;
using System.Net.Http.Json;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Devices;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Network;

internal sealed class ServerPingHistoryClient(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    IDeviceManagement devices, RemotePingHistory history, PublicHistoryAdmission admission) : IPingHistoryClient
{
    public async Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, CancellationToken token)
    {
        AuthenticationState? state = await authentication.GetCurrentStateAsync();
        if (!PingHistoryValidation.Valid(query)) throw new ArgumentException("Invalid Ping history query.");
        if (state.User.Identity?.IsAuthenticated != true)
            return await admission.ReadAsync(ct => history.QueryAsync(query, published: true, ct), token);
        if (!SessionLifetime.IsCurrent(state.User) || await identities.GetAsync(state.User, token) is null) throw new UnauthorizedAccessException();
        if (await devices.GetAsync(query.DeviceId, token) is null) return null;
        return await history.QueryAsync(query, published: false, token);
    }
}

internal sealed class RemotePingHistory(HttpClient client)
{
    public async Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, bool published, CancellationToken token)
    {
        string path = published ? "internal/v1/public-ping/history" : "internal/v1/ping/history";
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, query, token);
        if (published && response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token)
            ?? throw new InvalidOperationException("Network service returned empty Ping history.");
    }
}
