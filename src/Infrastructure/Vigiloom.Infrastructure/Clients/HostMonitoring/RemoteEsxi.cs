using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Security;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

internal sealed class RemoteEsxi(HttpClient client, IDataProtectionProvider keys) : IEsxiMonitoring
{
    public async Task<EsxiStatus> TestAsync(string address, EsxiLogin login, CancellationToken token)
    {
        EsxiTarget target = new(Guid.Empty, address, [], EsxiCredentials.Seal(keys, Guid.Empty, address, login));
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/esxi/test", target, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EsxiStatus>(cancellationToken: token);
    }

    public async Task<EsxiOverview?> ReadAsync(Guid deviceId, bool includeMachines, bool includeLogs, CancellationToken token, bool includeRuntime = false)
    {
        using HttpResponseMessage response = await client.GetAsync(
            $"internal/v1/esxi/{deviceId:D}?machines={includeMachines}&logs={includeLogs}&runtime={includeRuntime}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EsxiOverview>(cancellationToken: token);
    }

    public async Task<EsxiSample[]> PerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        string range = $"from={from.UtcDateTime:O}&until={until.UtcDateTime:O}";
        return await client.GetFromJsonAsync<EsxiSample[]>($"internal/v1/esxi/{deviceId:D}/performance?{range}", token) ?? [];
    }
}
