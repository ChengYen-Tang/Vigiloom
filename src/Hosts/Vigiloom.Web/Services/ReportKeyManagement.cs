using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Web.Services;

internal sealed class ReportKeyManagement(HttpClient client)
{
    public async Task<ManagedServiceSummary?> GetAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/services/{id:D}/report-key", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManagedServiceSummary>(cancellationToken: token);
    }

    public Task<ReportKeyRotationResult> RotateAsync(Guid id, byte[] version, Guid actor, CancellationToken token) =>
        PostAsync<ReportKeyRotationResult>($"internal/v1/services/{id:D}/report-key", new RotateReportKeyCommand(version, actor), token);

    private async Task<T> PostAsync<T>(string path, object command, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, command, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Observation service returned an empty response.");
    }
}
