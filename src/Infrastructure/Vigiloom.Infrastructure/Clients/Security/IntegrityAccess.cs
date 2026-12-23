using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class IntegrityAccess(IHttpClientFactory clients)
{
    private static string Path(Guid deviceId) => $"internal/v1/devices/{deviceId:D}/integrity/";

    public Task<DeviceIntegrityView> GetAsync(Guid deviceId, Guid? agentId, CancellationToken token) =>
        ReadAsync<DeviceIntegrityView>(agentId is { } id ? QueryHelpers.AddQueryString(Path(deviceId), "agentId", id.ToString("D")) : Path(deviceId), token);

    public Task<IntegrityChangePage> GetChangesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, Guid? scopeId, string? cursor, CancellationToken token) =>
        ReadAsync<IntegrityChangePage>(QueryHelpers.AddQueryString(Path(deviceId) + "changes", new Dictionary<string, string?>
        {
            ["from"] = from.ToString("O"), ["until"] = until.ToString("O"), ["scopeId"] = scopeId?.ToString("D"), ["cursor"] = cursor
        }), token);

    public async Task<IntegritySnapshotChunkView?> GetChunkAsync(Guid deviceId, Guid agentId, Guid scopeId, Guid snapshotId, int chunkIndex, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString(Path(deviceId) + $"scopes/{scopeId:D}/snapshots/{snapshotId:D}/chunks/{chunkIndex}", "agentId", agentId.ToString("D"));
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid integrity query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IntegritySnapshotChunkView>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty integrity chunk.");
    }

    private async Task<T> ReadAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid integrity query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty integrity response.");
    }
}
