using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent.Baseline;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class BaselineAccess(IHttpClientFactory clients)
{
    public async Task<DeviceBaselineView?> GetAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/devices/{deviceId:D}/baseline", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DeviceBaselineView>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty baseline.");
    }

    public async Task<BaselineExceptionStatus> RecordAsync(Guid deviceId, string sourceKey, Guid revisionId, string? reason, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync($"internal/v1/devices/{deviceId:D}/baseline-exceptions",
            new { Input = new BaselineExceptionInput(sourceKey, revisionId, reason ?? ""), ActorId = actor }, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BaselineExceptionStatus>(cancellationToken: token);
    }
}
