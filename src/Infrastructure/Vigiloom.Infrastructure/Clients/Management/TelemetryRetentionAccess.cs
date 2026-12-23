using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

/// <summary>Routes the existing retention workflow to its owning observation service after cutover.</summary>
public sealed class TelemetryRetentionAccess(HttpClient client)
{
    public async Task<TelemetryRetentionSnapshot> GetAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<TelemetryRetentionSnapshot>("internal/v1/telemetry-retention", token)
        ?? throw new InvalidOperationException("Observation service returned an empty retention policy.");

    public async Task<StabilitySettingsView> GetStabilityAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<StabilitySettingsView>("internal/v1/stability/settings", token)
        ?? throw new InvalidOperationException("Observation service returned an empty stability policy.");

    public async Task<bool> SaveStabilityAsync(StabilitySettingsView input, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PutAsJsonAsync("internal/v1/stability/settings", input, token);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid stability settings.");
        response.EnsureSuccessStatusCode();
        return true;
    }

    public Task<TelemetryRetentionPreview?> PreviewAsync(TelemetryRetentionPreviewRequest input, Guid actor, CancellationToken token) =>
        SendAsync<TelemetryRetentionPreview>(HttpMethod.Post, "internal/v1/telemetry-retention/preview", new TelemetryRetentionPreviewCommand(actor, input), token);

    public Task<TelemetryRetentionSnapshot?> UpdateAsync(TelemetryRetentionInput input, Guid actor, CancellationToken token) =>
        SendAsync<TelemetryRetentionSnapshot>(HttpMethod.Put, "internal/v1/telemetry-retention", new TelemetryRetentionUpdateCommand(actor, input), token);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object input, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(input) };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.Conflict) return default;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid retention request.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Observation service returned an empty retention response.");
    }
}
