using System.Net;
using System.Net.Http.Json;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Identity;

/// <summary>Offline maintenance of an installed Agent. Only the destination must be reachable.</summary>
public sealed class ServerChange(HttpClient http)
{
    public async Task ApplyAsync(IdentityVault vault, Uri current, Uri destination, Guid deviceId, CancellationToken token)
    {
        current = IdentityClient.NormalizeServer(current);
        destination = IdentityClient.NormalizeServer(destination);
        if (deviceId.Version != 7) throw new ArgumentException("Invalid installed device ID.", nameof(deviceId));
        (IdentityState? state, bool _) = await IdentityClient.ReadRegisteredAsync(vault, current, token);
        if (state is null || state.PendingSecret is not null)
            throw new InvalidOperationException("A registered Agent without pending credential rotation is required.");

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(destination, "api/v1/agent/identity"));
        request.Headers.Authorization = new("Bearer", $"vla_{state.AgentId:D}.{state.MachineSecret}");
        using HttpResponseMessage response = await http.SendAsync(request, token);
        if (response.StatusCode != HttpStatusCode.OK ||
            await response.Content.ReadFromJsonAsync<AgentIdentityResponse>(token) is not { } remote ||
            remote.AgentId != state.AgentId || remote.DeviceId != deviceId)
            throw new InvalidOperationException("The destination did not confirm the installed Agent and device.");

        await using IdentityVault.Session session = vault.Acquire();
        IdentityState? latest = await session.ReadAsync(token);
        if (latest?.AgentId != state.AgentId || latest.Server != state.Server ||
            latest.MachineSecret != state.MachineSecret || latest.PendingSecret is not null)
            throw new InvalidOperationException("The installed identity changed during verification.");
        if (latest.Server != destination.AbsoluteUri)
            await RebindAsync(session, latest, destination.AbsoluteUri, token);
    }

    // The service manager restores the original configuration before invoking this path.
    public static async Task RestoreAsync(IdentityVault vault, Uri attempted, Uri configured, CancellationToken token)
    {
        string previous = IdentityClient.NormalizeServer(configured).AbsoluteUri;
        await using IdentityVault.Session session = vault.Acquire();
        IdentityState? identity = await session.ReadAsync(token);
        if (identity?.AgentId is not { Version: 7 }) throw new InvalidOperationException("Missing Agent registration.");
        if (identity.Server == previous) return;
        if (identity.Server != IdentityClient.NormalizeServer(attempted).AbsoluteUri)
            throw new InvalidOperationException("Unexpected Agent server during rollback.");
        await RebindAsync(session, identity, previous, token);
    }

    private static async Task RebindAsync(IdentityVault.Session session, IdentityState identity, string destination, CancellationToken token)
    {
        string previous = identity.Server;
        Guid agentId = identity.AgentId!.Value;
        MetricLossLedger.ChangeServer(new(agentId, previous, session.DirectoryPath), destination);
        try { await session.ChangeServerAsync(identity, destination, token); }
        catch
        {
            MetricLossLedger.ChangeServer(new(agentId, destination, session.DirectoryPath), previous);
            throw;
        }
    }
}
