using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Core.Configuration;

/// <summary>Synchronizes inventory policy independently from transport configuration.</summary>
public sealed class AgentInventorySettingsClient(HttpClient http, TimeProvider clock)
{
    private const int MaximumResponseBytes = 4096;

    public async Task<AgentInventorySettingsSyncResult> LoadSavedAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        AgentSavedInventorySettings? saved = await new AgentInventorySettingsStore(vault, expected, identity.AgentId!.Value).ReadAsync(token);
        return saved is null ? new(AgentSettingsSyncStatus.NoSavedSettings) : new(AgentSettingsSyncStatus.Unchanged, saved);
    }

    public async Task<AgentInventorySettingsSyncResult> SyncAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        Guid id = identity.AgentId!.Value;
        AgentInventorySettingsStore store = new(vault, expected, id);
        AgentSavedInventorySettings? previous = await store.ReadAsync(token);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15), clock);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(expected, "api/v1/agent/inventory-settings?contract=2"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"vla_{id:D}.{identity.MachineSecret}");
            if (previous is not null) request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{previous.Snapshot.Revision}\""));
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (previous is null || !MatchesTag(response, previous.Snapshot.Revision)) return new(AgentSettingsSyncStatus.Invalid);
                return await SaveAsync(store, previous.Snapshot, previous, previous.SavedAt, timeout.Token, AgentSettingsSyncStatus.Unchanged);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(AgentSettingsSyncStatus.Unauthorized);
            if (response.StatusCode != HttpStatusCode.OK) return new(AgentSettingsSyncStatus.Unavailable);
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, timeout.Token);
            InventorySettingsSnapshot? snapshot = await response.Content.ReadFromJsonAsync<InventorySettingsSnapshot>(cancellationToken: timeout.Token);
            if (snapshot is null || !snapshot.IsValid() || !MatchesTag(response, snapshot.Revision)) return new(AgentSettingsSyncStatus.Invalid);
            bool unchanged = previous?.Snapshot.Revision == snapshot.Revision;
            return await SaveAsync(store, snapshot, previous, unchanged ? previous!.SavedAt : clock.GetUtcNow(), timeout.Token,
                unchanged ? AgentSettingsSyncStatus.Unchanged : AgentSettingsSyncStatus.Saved);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (HttpRequestException) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (JsonException) { return new(AgentSettingsSyncStatus.Invalid); }
    }

    private static bool MatchesTag(HttpResponseMessage response, string revision) =>
        response.Headers.ETag is { IsWeak: false } tag && string.Equals(tag.Tag, $"\"{revision}\"", StringComparison.Ordinal);

    private static async Task<AgentInventorySettingsSyncResult> SaveAsync(AgentInventorySettingsStore store, InventorySettingsSnapshot snapshot,
        AgentSavedInventorySettings? previous, DateTimeOffset savedAt, CancellationToken token, AgentSettingsSyncStatus status)
    {
        try { return new(status, await store.SaveAsync(snapshot, previous?.SaveToken, savedAt, token)); }
        catch (AgentSettingsConflictException) { return new(AgentSettingsSyncStatus.Conflict, await store.ReadAsync(token)); }
    }
}

public sealed record AgentInventorySettingsSyncResult(AgentSettingsSyncStatus Status, AgentSavedInventorySettings? Settings = null);
