using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Contracts.Agent.Baseline;

namespace Vigiloom.Agent.Core.Configuration;

/// <summary>Synchronizes the registered Agent's last valid baseline policy.</summary>
public sealed class AgentBaselineSettingsClient(HttpClient http, TimeProvider clock)
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;

    public async Task<AgentBaselineSettingsSyncResult> LoadSavedAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        AgentSavedBaselineSettings? saved = await new AgentBaselineSettingsStore(vault, expected, identity.AgentId!.Value).ReadAsync(token);
        return saved is null ? new(AgentSettingsSyncStatus.NoSavedSettings) : new(AgentSettingsSyncStatus.Unchanged, saved);
    }

    public async Task<AgentBaselineSettingsSyncResult> SyncAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? AgentSettingsSyncStatus.ServerMismatch : AgentSettingsSyncStatus.NotRegistered);
        Guid id = identity.AgentId!.Value;
        AgentBaselineSettingsStore store = new(vault, expected, id);
        AgentSavedBaselineSettings? previous = await store.ReadAsync(token);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15), clock);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(expected, "api/v1/agent/baseline-settings"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"vla_{id:D}.{identity.MachineSecret}");
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(AgentSettingsSyncStatus.Unauthorized);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(AgentSettingsSyncStatus.Unsupported);
            if (response.StatusCode != HttpStatusCode.OK) return new(AgentSettingsSyncStatus.Unavailable);
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, timeout.Token);
            BaselineSettingsSnapshot? snapshot = await response.Content.ReadFromJsonAsync<BaselineSettingsSnapshot>(cancellationToken: timeout.Token);
            if (snapshot is null || !snapshot.IsValid()) return new(AgentSettingsSyncStatus.Invalid);
            try
            {
                if (previous?.Snapshot.Revision == snapshot.Revision)
                    return new(AgentSettingsSyncStatus.Unchanged, await store.ConfirmAsync(previous.SaveToken, timeout.Token));
                return new(AgentSettingsSyncStatus.Saved, await store.SaveAsync(snapshot, previous?.SaveToken, clock.GetUtcNow(), timeout.Token));
            }
            catch (AgentSettingsConflictException) { return new(AgentSettingsSyncStatus.Conflict, await store.ReadAsync(timeout.Token)); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (HttpRequestException) { return new(AgentSettingsSyncStatus.Unavailable); }
        catch (JsonException) { return new(AgentSettingsSyncStatus.Invalid); }
        catch (InvalidDataException) { return new(AgentSettingsSyncStatus.Invalid); }
    }
}

public sealed record AgentBaselineSettingsSyncResult(AgentSettingsSyncStatus Status, AgentSavedBaselineSettings? Settings = null);
