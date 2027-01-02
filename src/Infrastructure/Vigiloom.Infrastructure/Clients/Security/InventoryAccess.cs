using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class InventoryAccess(IHttpClientFactory clients)
{
    private static string Path(Guid deviceId) => $"internal/v1/devices/{deviceId:D}/inventory/";

    public Task<DeviceInventoryView> GetAsync(Guid deviceId, Guid? agentId, CancellationToken token) =>
        ReadAsync<DeviceInventoryView>(agentId is { } id ? QueryHelpers.AddQueryString(Path(deviceId), "agentId", id.ToString("D")) : Path(deviceId), token);

    public Task<RuntimePage> GetRuntimeAsync(Guid deviceId, Guid agentId, InventorySource source, string? search,
        string? state, string? protocol, int? port, int page, CancellationToken token, string? sort = null) =>
        ReadAsync<RuntimePage>(QueryHelpers.AddQueryString(Path(deviceId) + "runtime", new Dictionary<string, string?>
        {
            ["agentId"] = agentId.ToString("D"), ["source"] = source.ToString(), ["search"] = search,
            ["state"] = state, ["protocol"] = protocol, ["port"] = port?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture), ["sort"] = sort
        }), token);

    public Task<InventorySoftwarePage> GetSoftwareAsync(Guid deviceId, Guid agentId, InventorySource? source, string? search, int page, CancellationToken token) =>
        ReadAsync<InventorySoftwarePage>(QueryHelpers.AddQueryString(Path(deviceId) + "software", new Dictionary<string, string?>
        {
            ["agentId"] = agentId.ToString("D"), ["source"] = source?.ToString(), ["search"] = search,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), token);

    public async Task<int?> GetPendingUpdatesAsync(Guid deviceId, Guid agentId, CancellationToken token) =>
        (await ReadAsync<PendingUpdates>(QueryHelpers.AddQueryString(Path(deviceId) + "pending-updates", "agentId", agentId.ToString("D")), token)).Count;

    private sealed record PendingUpdates(int? Count);

    public Task<InventoryChangePage> GetChangesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, InventorySource? source, string? cursor, CancellationToken token) =>
        ReadAsync<InventoryChangePage>(QueryHelpers.AddQueryString(Path(deviceId) + "changes", new Dictionary<string, string?>
        {
            ["from"] = from.ToString("O"), ["until"] = until.ToString("O"),
            ["source"] = source is null ? null : ((int)source.Value).ToString(), ["cursor"] = cursor
        }), token);

    public async Task<InventorySnapshotChunkView?> GetChunkAsync(Guid deviceId, Guid agentId, InventorySource source, Guid snapshotId, int chunkIndex, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString(Path(deviceId) + $"{(int)source}/snapshots/{snapshotId:D}/chunks/{chunkIndex}", "agentId", agentId.ToString("D"));
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid inventory query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<InventorySnapshotChunkView>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty inventory chunk.");
    }

    private async Task<T> ReadAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid inventory query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty inventory response.");
    }
}
