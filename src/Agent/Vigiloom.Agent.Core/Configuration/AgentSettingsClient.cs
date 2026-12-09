using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Configuration;

/// <summary>Fetches and durably stores the registered Agent's transport scheduling settings.</summary>
public sealed class AgentSettingsClient(HttpClient http, TimeProvider clock)
{
    private const int MaximumResponseBytes = 4096;

    public static async Task<AgentSettingsOwner?> GetOwnerAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool _) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        return identity is null ? null : new(identity.AgentId!.Value, expected.AbsoluteUri, vault.StateDirectory);
    }

    /// <summary>Load the last-good snapshot without requiring a network connection.</summary>
    public async Task<AgentSettingsSyncResult> LoadSavedAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        AgentAppliedSettings? saved = await new AgentSettingsStore(vault, expected, identity.AgentId!.Value).ReadAsync(token);
        return saved is null ? new(AgentSettingsSyncStatus.NoSavedSettings) : new(AgentSettingsSyncStatus.Unchanged, saved);
    }

    public async Task<AgentSettingsSyncResult> SyncAsync(IdentityVault vault, Uri server, CancellationToken token,
        Func<Uri, string, CancellationToken, Task<AgentSettingsSnapshot?>>? readConnected = null)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        Guid id = identity.AgentId!.Value;
        AgentSettingsStore store = new(vault, expected, id);
        AgentAppliedSettings? previous = await store.ReadAsync(token);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15), clock);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            string credential = $"vla_{id:D}.{identity.MachineSecret}";
            if (readConnected is not null && await readConnected(expected, credential, timeout.Token) is { } pushed)
                return pushed.IsValid() ? await ApplyAsync(store, previous, pushed, timeout.Token) : new(AgentSettingsSyncStatus.Invalid);
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(expected, "api/v1/agent/settings?features=1"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            if (previous is not null) request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{previous.Snapshot.EntityTag}\""));
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (previous is null || !MatchesTag(response, previous.Snapshot.EntityTag)) return new(AgentSettingsSyncStatus.Invalid);
                return await FenceUnchangedAsync(store, previous, timeout.Token);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(AgentSettingsSyncStatus.Unauthorized);
            if (response.StatusCode != HttpStatusCode.OK) return new(AgentSettingsSyncStatus.Unavailable);
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, timeout.Token);
            AgentSettingsSnapshot? snapshot = await response.Content.ReadFromJsonAsync<AgentSettingsSnapshot>(cancellationToken: timeout.Token);
            if (snapshot is null || !snapshot.IsValid() || !MatchesTag(response, snapshot.EntityTag)) return new(AgentSettingsSyncStatus.Invalid);
            return await ApplyAsync(store, previous, snapshot, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (HttpRequestException) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (JsonException) { return new(AgentSettingsSyncStatus.Invalid); }
    }

    private async Task<AgentSettingsSyncResult> ApplyAsync(AgentSettingsStore store, AgentAppliedSettings? previous,
        AgentSettingsSnapshot snapshot, CancellationToken token)
    {
        if (previous is not null && previous.Snapshot == snapshot) return await FenceUnchangedAsync(store, previous, token);
        try
        {
            AgentAppliedSettings saved = await store.SaveAsync(snapshot, previous?.SaveToken, clock.GetUtcNow(), token);
            return new(AgentSettingsSyncStatus.Saved, saved);
        }
        catch (AgentSettingsConflictException)
        {
            return new(AgentSettingsSyncStatus.Conflict, await store.ReadAsync(token));
        }
    }

    private static bool MatchesTag(HttpResponseMessage response, string revision) =>
        response.Headers.ETag is { IsWeak: false } tag && string.Equals(tag.Tag, $"\"{revision}\"", StringComparison.Ordinal);

    private static async Task<AgentSettingsSyncResult> FenceUnchangedAsync(AgentSettingsStore store, AgentAppliedSettings previous, CancellationToken token)
    {
        try
        {
            // Even an unchanged observation must fence older in-flight responses.
            AgentAppliedSettings fenced = await store.SaveAsync(previous.Snapshot, previous.SaveToken, previous.AppliedAt, token);
            return new(AgentSettingsSyncStatus.Unchanged, fenced);
        }
        catch (AgentSettingsConflictException)
        {
            return new(AgentSettingsSyncStatus.Conflict, await store.ReadAsync(token));
        }
    }
}

public enum AgentSettingsSyncStatus { Saved, Unchanged, NoSavedSettings, NotRegistered, ServerMismatch, Unauthorized, Unavailable, Invalid, Conflict, Unsupported }
public sealed record AgentSettingsSyncResult(AgentSettingsSyncStatus Status, AgentAppliedSettings? Settings = null);
public sealed record AgentSettingsOwner(Guid AgentId, string Server, string StateDirectory)
{
    public bool Matches(Guid agentId, Uri server, IdentityVault vault) => AgentId == agentId &&
        string.Equals(Server, server.AbsoluteUri, StringComparison.Ordinal) &&
        string.Equals(StateDirectory, vault.StateDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
public sealed record AgentConfigurationObservation(AgentSettingsOwner Owner, AgentConfigurationReport Report);
