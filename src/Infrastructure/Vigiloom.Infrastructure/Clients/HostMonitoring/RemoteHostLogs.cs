using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public sealed class RemoteHostLogs(HttpClient client, IDeviceManagement devices) : IHostLogHistory
{
    public Task<HostLogPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter = null) =>
        ReadAsync(deviceId, from, until, cursor, sourceId, token, filter, true);

    public async Task<HostLogPage?> ReadAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor,
        Guid? sourceId, CancellationToken token, HostLogFilter? filter, bool summaryOnly)
    {
        if (deviceId == Guid.Empty || until <= from || until - from > TimeSpan.FromDays(31) || sourceId is { Version: not 7 })
            throw new ArgumentException("Invalid host log query.");
        if (await devices.GetAsync(deviceId, token) is null) return null;
        string path = QueryHelpers.AddQueryString($"internal/v1/host-logs/{deviceId:D}", new Dictionary<string, string?>
        {
            ["from"] = from.ToUniversalTime().ToString("O"), ["until"] = until.ToUniversalTime().ToString("O"),
            ["cursor"] = cursor, ["sourceId"] = sourceId?.ToString("D"), ["kind"] = filter?.SourceKind?.ToString(),
            ["page"] = cursor is null && filter is { Page: > 1 } ? filter.Page.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["level"] = filter?.Level, ["search"] = filter?.Search, ["summaryOnly"] = summaryOnly ? "true" : null,
            ["channel"] = filter?.Channel, ["provider"] = filter?.Provider, ["eventId"] = filter?.EventId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["exact"] = filter?.Exact == true ? "true" : null, ["facets"] = filter?.IncludeFacets == true ? "true" : null,
            ["user"] = filter?.User, ["process"] = filter?.Process
        });
        using HttpResponseMessage response = await client.GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid host log query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<HostLogPage>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations returned an empty host log page.");
    }
}
