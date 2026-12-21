using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class DetectionAccess(IHttpClientFactory clients)
{
    public Task<SigmaDetectionEventPage?> GetEventsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) =>
        ReadAsync<SigmaDetectionEventPage>(deviceId, "sigma", from, until, cursor, null, token);
    public Task<SigmaDetectionGapPage?> GetGapsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, CancellationToken token) =>
        ReadAsync<SigmaDetectionGapPage>(deviceId, "sigma-gaps", from, until, cursor, null, token);
    public Task<IocDetectionPage?> GetIocAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, int page, CancellationToken token) =>
        ReadAsync<IocDetectionPage>(deviceId, "ioc", from, until, null, page, token);

    private async Task<T?> ReadAsync<T>(Guid deviceId, string kind, DateTimeOffset from, DateTimeOffset until, string? cursor, int? page, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString($"internal/v1/devices/{deviceId:D}/detections/{kind}", new Dictionary<string, string?>
        {
            ["from"] = from.ToString("O"), ["until"] = until.ToString("O"), ["cursor"] = cursor, ["page"] = page?.ToString()
        });
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid detection query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty detection response.");
    }
}
